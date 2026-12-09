using Microsoft.Extensions.DependencyInjection;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Nightware.Adapters.Ai.Tests;

/// <summary>Each kind's model list against WireMock (Ollama's and the laya-mlx bridge's shapes as they answered on the dev host).</summary>
public sealed class AiModelCatalogTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly ServiceProvider _provider = new ServiceCollection().AddLogging().AddAiClassifier().BuildServiceProvider();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IAiModelCatalog Catalog => _provider.GetRequiredService<IAiModelCatalog>();

    private Uri Url(string path = "") => new(_server.Url + path);

    public void Dispose()
    {
        _server.Dispose();
        _provider.Dispose();
    }

    private void Answer(string path, string body, int status = 200) =>
        _server.Given(Request.Create().WithPath(path).UsingGet()).RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));

    private IDictionary<string, WireMock.Types.WireMockList<string>> SentHeaders() => _server.LogEntries.Single().RequestMessage!.Headers!;

    [Fact]
    public async Task Ollama_lists_its_tags_sorted()
    {
        Answer("/api/tags", """{"models":[{"name":"qwen3.8:27b-mlx","model":"qwen3.8:27b-mlx"},{"name":"gemma4:26b","model":"gemma4:26b"}]}""");

        (await Catalog.ListAsync(AiProviderKind.Ollama, Url(), null, Ct)).Value.ShouldBe(["gemma4:26b", "qwen3.8:27b-mlx"]);
        SentHeaders().ContainsKey("Authorization").ShouldBeFalse();
    }

    [Fact]
    public async Task An_openai_compatible_server_lists_its_models_with_the_key()
    {
        Answer("/v1/models", """{"object":"list","data":[{"id":"gpt-5-mini"},{"id":"whisper-1"}]}""");

        (await Catalog.ListAsync(AiProviderKind.OpenAiCompatible, Url("/v1"), "sk-1", Ct)).Value.ShouldBe(["gpt-5-mini", "whisper-1"]);
        SentHeaders()["Authorization"].Single().ShouldBe("Bearer sk-1");
    }

    [Fact]
    public async Task The_laya_bridge_names_the_one_model_it_serves()
    {
        Answer("/v1/models", """{"object": "list", "data": [{"id": "aac6fef/laya-mlx", "object": "model", "owned_by": "laya-mlx"}]}""");

        (await Catalog.ListAsync(AiProviderKind.TypeSafe, Url(), null, Ct)).Value.ShouldBe(["aac6fef/laya-mlx"]);
    }

    [Fact]
    public async Task Laya_serve_without_a_model_list_names_the_checkpoints_its_health_lists_with_the_key()
    {
        // As laya 0.5.13 answered: no /v1/models, and /health names its loaded checkpoints only with the key.
        _server.Given(Request.Create().WithPath("/v1/models").UsingGet()).RespondWith(Response.Create().WithStatusCode(404));
        _server.Given(Request.Create().WithPath("/health").UsingGet().WithHeader("Authorization", "Bearer lk"))
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"status":"ok","loaded":["english","multilingual"],"device":"cpu"}"""));
        _server.Given(Request.Create().WithPath("/health").UsingGet().WithHeader("Authorization", "Bearer wrong"))
            .RespondWith(Response.Create().WithStatusCode(401));
        _server.Given(Request.Create().WithPath("/health").UsingGet()).AtPriority(10).RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"status":"ok"}"""));

        (await Catalog.ListAsync(AiProviderKind.TypeSafe, Url(), "lk", Ct)).Value.ShouldBe(["english", "multilingual"]);
        (await Catalog.ListAsync(AiProviderKind.TypeSafe, Url(), "wrong", Ct)).Error!.Message.ShouldContain("check the API key");
        (await Catalog.ListAsync(AiProviderKind.TypeSafe, Url(), null, Ct)).Error!.Message.ShouldContain("without its API key");
    }

    [Fact]
    public async Task Anthropic_and_gemini_are_asked_with_their_own_headers()
    {
        Answer("/v1/models", """{"data":[{"id":"claude-haiku-5-5","type":"model"}]}""");
        (await Catalog.ListAsync(AiProviderKind.Anthropic, Url(), "ak", Ct)).Value.ShouldBe(["claude-haiku-5-5"]);
        SentHeaders()["x-api-key"].Single().ShouldBe("ak");
        SentHeaders()["anthropic-version"].ShouldNotBeEmpty();

        _server.ResetLogEntries();
        Answer("/v1beta/models", """{"models":[{"name":"models/gemini-3-flash"},{"name":"models/gemini-3-pro"}]}""");
        (await Catalog.ListAsync(AiProviderKind.Gemini, Url(), "gk", Ct)).Value.ShouldBe(["gemini-3-flash", "gemini-3-pro"]);
        SentHeaders()["x-goog-api-key"].Single().ShouldBe("gk");
    }

    [Theory]
    [InlineData(401, "check the API key")]
    [InlineData(404, "HTTP 404")]
    public async Task A_refusal_says_what_to_check(int status, string says)
    {
        Answer("/api/tags", "{}", status);

        Error error = (await Catalog.ListAsync(AiProviderKind.Ollama, Url(), null, Ct)).Error!;

        error.Kind.ShouldBe(ErrorKind.Validation);
        error.Message.ShouldContain(says);
    }

    [Fact]
    public async Task An_empty_list_or_an_answer_that_is_not_json_is_a_validation_error()
    {
        Answer("/api/tags", """{"models":[]}""");
        (await Catalog.ListAsync(AiProviderKind.Ollama, Url(), null, Ct)).Error!.Target.ShouldBe("model");

        _server.Reset();
        _server.Given(Request.Create().WithPath("/api/tags").UsingGet()).RespondWith(Response.Create().WithStatusCode(200).WithBody("<html>login</html>"));
        (await Catalog.ListAsync(AiProviderKind.Ollama, Url(), null, Ct)).Error!.Message.ShouldContain("did not answer like a Ollama server");
    }

    [Fact]
    public async Task An_unreachable_url_is_a_validation_error()
    {
        Error error = (await Catalog.ListAsync(AiProviderKind.Ollama, new Uri("http://127.0.0.1:1"), null, Ct)).Error!;

        error.Target.ShouldBe("url");
        error.Message.ShouldContain("cannot reach");
    }
}
