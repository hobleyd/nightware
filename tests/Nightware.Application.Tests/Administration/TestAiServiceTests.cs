using Microsoft.Extensions.Time.Testing;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class TestAiServiceTests
{
    private readonly AdminTestBed _bed = new();
    private readonly IMessageClassifier _classifier = Substitute.For<IMessageClassifier>();
    private readonly IMailAi _mail = Substitute.For<IMailAi>();
    private readonly FakeSealer _sealer = new();
    private readonly FakeTimeProvider _time = new();

    public TestAiServiceTests()
    {
        _bed.ActAsGlobal();
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Off)
        {
            SealedHookConfig = new AiServicesConfig(
                new AiServiceSlot(new AiEndpoint(AiProviderKind.Anthropic, null, "claude-haiku-5-5"), "sk-stored", null), null, MailClassifier.BuiltIn).Seal(_sealer),
        });
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(c =>
        {
            _time.Advance(TimeSpan.FromSeconds(1.5));
            return Result<MessageVerdict>.Success(new MessageVerdict(SpamCategories.Phishing, 0.97));
        });
    }

    private static CancellationToken Ct => AdminTestBed.Ct;

    private TestAiService Test => new(_bed.Actor, _classifier, _mail, _sealer, _time);

    [Fact]
    public async Task The_service_as_entered_classifies_the_phishing_sample_and_is_timed()
    {
        AiServiceTest test = (await Test.ExecuteAsync("ollama", "http://host.docker.internal:11434", "gemma4:26b", null, Ct)).Value;

        test.ShouldBe(new AiServiceTest(SpamCategories.Phishing, 0.97, TimeSpan.FromSeconds(1.5)));
        test.Recognised.ShouldBeTrue();
        await _classifier.Received(1).ClassifyAsync(
            Arg.Is<SpamHookConfig>(c => c.Kind == AiProviderKind.Ollama && c.Model == "gemma4:26b" && c.ApiKey == null),
            TestAiService.Sample, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_stored_key_is_used_only_for_the_same_service_and_laya_needs_no_model()
    {
        await Test.ExecuteAsync("anthropic", null, "claude-haiku-5-5", null, Ct);
        await _classifier.Received(1).ClassifyAsync(Arg.Is<SpamHookConfig>(c => c.ApiKey == "sk-stored"), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>());

        await Test.ExecuteAsync("typesafe", "http://laya:8766", "ignored", null, Ct);
        await _classifier.Received(1).ClassifyAsync(Arg.Is<SpamHookConfig>(c => c.Kind == AiProviderKind.TypeSafe && c.Model == "" && c.ApiKey == null), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("skynet", "http://x", "m", "kind")]
    [InlineData("ollama", null, "m", "url")]
    [InlineData("ollama", "http://x", null, "model")]
    public async Task What_is_entered_is_checked_first(string kind, string? url, string? model, string target)
    {
        (await Test.ExecuteAsync(kind, url, model, null, Ct)).Error!.Target.ShouldBe(target);
        await _classifier.DidNotReceiveWithAnyArgs().ClassifyAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_service_that_fails_is_a_validation_error_and_only_global_admins_test()
    {
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("The AI service is unreachable."));
        (await Test.ExecuteAsync("ollama", "http://x:11434", "m", null, Ct)).Error!.Message.ShouldBe("The AI service is unreachable.");

        _bed.ActAsEntityAdmin();
        (await Test.ExecuteAsync("ollama", "http://x:11434", "m", null, Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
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
