using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class ListAiModelsTests
{
    private static readonly Uri Ollama = new("http://host.docker.internal:11434");

    private readonly AdminTestBed _bed = new();
    private readonly IAiModelCatalog _catalog = Substitute.For<IAiModelCatalog>();
    private readonly IMailAi _mail = Substitute.For<IMailAi>();
    private readonly FakeSealer _sealer = new();

    public ListAiModelsTests()
    {
        _bed.ActAsGlobal();
        _catalog.ListAsync(default, default, default, Ct).ReturnsForAnyArgs(Result<IReadOnlyList<string>>.Success(["gemma4:26b"]));
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook)
        {
            SealedHookConfig = new SpamHookConfig(AiProviderKind.OpenAiCompatible, new Uri("https://api.example/v1"), "m", "sk-stored").Seal(_sealer),
        });
    }

    private static CancellationToken Ct => AdminTestBed.Ct;

    private ListAiModels List => new(_bed.Actor, _catalog, _mail, _sealer);

    [Fact]
    public async Task Global_admins_list_a_services_models()
    {
        (await List.ExecuteAsync("ollama", "http://host.docker.internal:11434", null, Ct)).Value.ShouldBe(["gemma4:26b"]);
        await _catalog.Received(1).ListAsync(AiProviderKind.Ollama, Ollama, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Others_are_refused_before_anything_is_asked()
    {
        _bed.ActAsEntityAdmin();

        (await List.ExecuteAsync("ollama", "http://host.docker.internal:11434", null, Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
        await _catalog.DidNotReceiveWithAnyArgs().ListAsync(default, default, default, Ct);
    }

    [Theory]
    [InlineData("skynet", "http://x", "kind")]
    [InlineData("ollama", null, "url")]
    [InlineData("ollama", "ftp://x", "url")]
    public async Task The_kind_and_url_are_checked(string kind, string? url, string target) =>
        (await List.ExecuteAsync(kind, url, null, Ct)).Error!.Target.ShouldBe(target);

    [Fact]
    public async Task A_typed_key_is_used_and_otherwise_the_stored_one_only_for_the_same_service()
    {
        await List.ExecuteAsync("openai", "https://api.example/v1/", null, Ct);
        await _catalog.Received(1).ListAsync(AiProviderKind.OpenAiCompatible, Arg.Any<Uri>(), "sk-stored", Arg.Any<CancellationToken>());

        await List.ExecuteAsync("openai", "https://other.example/v1", null, Ct);
        await _catalog.Received(1).ListAsync(AiProviderKind.OpenAiCompatible, new Uri("https://other.example/v1"), null, Arg.Any<CancellationToken>());

        await List.ExecuteAsync("openai", "https://other.example/v1", " sk-typed ", Ct);
        await _catalog.Received(1).ListAsync(AiProviderKind.OpenAiCompatible, new Uri("https://other.example/v1"), "sk-typed", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cloud_services_are_listed_without_a_url()
    {
        await List.ExecuteAsync("anthropic", null, "k", Ct);

        await _catalog.Received(1).ListAsync(AiProviderKind.Anthropic, null, "k", Arg.Any<CancellationToken>());
    }

    private sealed class FakeSealer : Nightware.Application.Administration.ISecretSealer
    {
        public string Seal(string purpose, string secret) => purpose + "|" + secret;

        public bool TryUnseal(string purpose, string sealedSecret, out string secret)
        {
            bool ours = sealedSecret.StartsWith(purpose + "|", StringComparison.Ordinal);
            secret = ours ? sealedSecret[(purpose.Length + 1)..] : string.Empty;
            return ours;
        }
    }
}
