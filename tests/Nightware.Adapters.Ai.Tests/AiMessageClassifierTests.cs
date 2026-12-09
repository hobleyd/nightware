using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Nightware.Adapters.Ai.Tests;

/// <summary>Each kind of AI service on its own wire, against WireMock (answer shapes as the providers document them; Jev's from the laya-mlx bridge).</summary>
public sealed class AiMessageClassifierTests : IDisposable
{
    private static readonly InboundMessage Phish = new(
        "203.0.113.7",
        "security@paypa1-verify.example",
        ["alice@acme.example"],
        [KeyValuePair.Create("From", " \"PayPal Security\" <security@paypa1-verify.example>\r\n"), KeyValuePair.Create("Subject", " Your account is limited\r\n"), KeyValuePair.Create("Content-Type", " text/html\r\n")],
        "<p>Confirm your card details at <a href=\"http://paypa1-verify.example/login\">PayPal</a></p>");

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly ServiceProvider _provider = new ServiceCollection().AddLogging().AddAiClassifier().BuildServiceProvider();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMessageClassifier Classifier => _provider.GetRequiredService<IMessageClassifier>();

    public void Dispose()
    {
        _server.Dispose();
        _provider.Dispose();
    }

    private SpamHookConfig Config(AiProviderKind kind, string path = "", string? key = null) =>
        new(kind, new Uri(_server.Url + path), "m1", key);

    private void Answer(string path, string body, int status = 200) =>
        _server.Given(Request.Create().WithPath(path).UsingPost()).RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json").WithBody(body));

    private JsonObject Sent() => JsonNode.Parse(_server.LogEntries.Single().RequestMessage!.Body!)!.AsObject();

    private IDictionary<string, WireMock.Types.WireMockList<string>> SentHeaders() => _server.LogEntries.Single().RequestMessage!.Headers!;

    [Fact]
    public async Task Ollama_gets_a_schema_and_answers_in_its_message()
    {
        Answer("/api/chat", """{"model":"m1","message":{"role":"assistant","content":"{\n  \"category\": \"phishing\",\n  \"confidence\": 0.99\n}"},"done":true}""");

        MessageVerdict verdict = (await Classifier.ClassifyAsync(Config(AiProviderKind.Ollama), Phish, Ct)).Value;

        verdict.ShouldBe(new MessageVerdict("phishing", 0.99));
        JsonObject body = Sent();
        body["stream"]!.GetValue<bool>().ShouldBeFalse();
        body["format"]!["properties"]!["category"]!["enum"]!.AsArray().Count.ShouldBe(7);
        body["messages"]![1]!["content"]!.GetValue<string>().ShouldContain("paypa1-verify.example");
        SentHeaders().ContainsKey("Authorization").ShouldBeFalse();
    }

    [Fact]
    public async Task Chat_models_see_the_senders_authentication_and_jev_does_not()
    {
        InboundMessage checkedPhish = Phish with { Authentication = new SenderAuthentication("none", "none", "fail") };
        Answer("/api/chat", """{"message":{"content":"{\"category\":\"phishing\",\"confidence\":0.9}"}}""");
        await Classifier.ClassifyAsync(Config(AiProviderKind.Ollama), checkedPhish, Ct);
        Sent()["messages"]![1]!["content"]!.GetValue<string>().ShouldContain("\"dmarc\":\"fail\"");
        AiMessageClassifier.Instructions.ShouldContain("fromDomainVerified");

        _server.ResetLogEntries();
        Answer("/v1/systemone", """{"answers":{"category":{"choice":"phishing","probabilities":{"phishing":0.9}},"impersonation":{"noul":0.1},"credential_request":{"noul":0.1}}}""");
        await Classifier.ClassifyAsync(Config(AiProviderKind.TypeSafe), checkedPhish, Ct);
        Sent()["state"]!.GetValue<string>().ShouldNotContain("authentication");
    }

    [Fact]
    public async Task Openai_compatible_servers_get_json_mode_and_a_bearer_key()
    {
        Answer("/v1/chat/completions", """{"choices":[{"message":{"role":"assistant","content":"{\"category\":\"bulk_spam\",\"confidence\":0.8}"}}]}""");

        MessageVerdict verdict = (await Classifier.ClassifyAsync(Config(AiProviderKind.OpenAiCompatible, "/v1", "sk-1"), Phish, Ct)).Value;

        verdict.Category.ShouldBe("bulk_spam");
        Sent()["response_format"]!["type"]!.GetValue<string>().ShouldBe("json_object");
        SentHeaders()["Authorization"].ShouldBe(["Bearer sk-1"]);
    }

    [Fact]
    public async Task Anthropic_gets_its_headers_and_structured_output_and_the_text_block_is_read()
    {
        Answer("/v1/messages", """{"content":[{"type":"thinking","thinking":""},{"type":"text","text":"{\"category\":\"phishing\",\"confidence\":0.93}"}],"stop_reason":"end_turn"}""");

        MessageVerdict verdict = (await Classifier.ClassifyAsync(Config(AiProviderKind.Anthropic, key: "ant-key"), Phish, Ct)).Value;

        verdict.ShouldBe(new MessageVerdict("phishing", 0.93));
        SentHeaders()["x-api-key"].ShouldBe(["ant-key"]);
        SentHeaders()["anthropic-version"].ShouldBe([AiMessageClassifier.AnthropicVersion]);
        JsonObject body = Sent();
        body["output_config"]!["format"]!["type"]!.GetValue<string>().ShouldBe("json_schema");
        body["system"]!.GetValue<string>().ShouldContain("untrusted data");
    }

    [Fact]
    public async Task An_anthropic_refusal_is_an_error_not_a_verdict()
    {
        Answer("/v1/messages", """{"content":[],"stop_reason":"refusal"}""");

        (await Classifier.ClassifyAsync(Config(AiProviderKind.Anthropic, key: "k"), Phish, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task Gemini_gets_json_mode_and_its_key_header()
    {
        Answer("/v1beta/models/m1:generateContent", """{"candidates":[{"content":{"parts":[{"text":"{\"category\":\"legitimate\",\"confidence\":0.7}"}]}}]}""");

        MessageVerdict verdict = (await Classifier.ClassifyAsync(Config(AiProviderKind.Gemini, key: "g-key"), Phish, Ct)).Value;

        verdict.Category.ShouldBe("legitimate");
        SentHeaders()["x-goog-api-key"].ShouldBe(["g-key"]);
        Sent()["generationConfig"]!["responseMimeType"]!.GetValue<string>().ShouldBe("application/json");
    }

    [Fact]
    public async Task Jev_gets_a_choice_and_two_signals_and_its_probability_is_the_confidence()
    {
        // As the laya-mlx bridge answered the step 0 probe.
        Answer("/v1/systemone", """{"model":"aac6fef/laya-mlx","answers":{"category":{"type":"choice","confidence":0.40,"choice":"bulk_spam","probabilities":{"legitimate":0.06,"bulk_spam":0.685,"phishing":0.19}},"impersonation":{"type":"noul","noul":0.5},"credential_request":{"type":"noul","noul":0.9}}}""");

        MessageVerdict verdict = (await Classifier.ClassifyAsync(Config(AiProviderKind.TypeSafe), Phish, Ct)).Value;

        verdict.ShouldBe(new MessageVerdict("bulk_spam", 0.685));
        Sent().ContainsKey("model").ShouldBeFalse("laya-serve refuses a model name it does not publish");
        JsonObject questions = Sent()["questions"]!.AsObject();
        questions["category"]!["type"]!.GetValue<string>().ShouldBe("choice");
        questions["category"]!["criteria"]!.AsObject().Count.ShouldBe(7);
        questions["impersonation"]!["type"]!.GetValue<string>().ShouldBe("noul");
    }

    [Fact]
    public void An_impersonating_credential_request_is_phishing_whatever_jev_chose()
    {
        JsonNode answer = JsonNode.Parse("""{"answers":{"category":{"choice":"bulk_spam","probabilities":{"bulk_spam":0.685}},"impersonation":{"noul":0.88},"credential_request":{"noul":0.95}}}""")!;

        AiMessageClassifier.ReadJev(answer).Value.ShouldBe(new MessageVerdict("phishing", 0.88));
    }

    [Fact]
    public async Task A_refused_or_unreachable_service_is_an_error()
    {
        Answer("/api/chat", """{"error":"model not found"}""", 404);
        (await Classifier.ClassifyAsync(Config(AiProviderKind.Ollama), Phish, Ct)).Error!.Kind.ShouldBe(ErrorKind.BackendUnavailable);

        var gone = new SpamHookConfig(AiProviderKind.Ollama, new Uri("http://127.0.0.1:9"), "m", null);
        (await Classifier.ClassifyAsync(gone, Phish, Ct)).Error!.Kind.ShouldBe(ErrorKind.BackendUnavailable);
    }

    [Theory]
    [InlineData("```json\n{\"category\": \"Bulk Spam\", \"confidence\": \"0.6\"}\n```", "bulk_spam", 0.6)]
    [InlineData("Sure! {\"category\":\"newsletter\"}", "newsletter", 0.5)]
    public void Verdicts_are_read_through_fences_prose_and_loose_types(string text, string category, double confidence) =>
        AiMessageClassifier.ParseVerdict(text).Value.ShouldBe(new MessageVerdict(category, confidence));

    [Theory]
    [InlineData("no json here")]
    [InlineData("{\"category\":\"ham\"}")]
    [InlineData("{not json}")]
    public void Unusable_answers_are_errors(string text) => AiMessageClassifier.ParseVerdict(text).IsSuccess.ShouldBeFalse();

    [Fact]
    public void Cloud_services_default_to_their_own_url_and_local_ones_need_one()
    {
        AiMessageClassifier.At(null, "https://api.anthropic.com", "v1/messages").ShouldBe(new Uri("https://api.anthropic.com/v1/messages"));
        AiMessageClassifier.At(new Uri("http://ollama:11434/"), null, "api/chat").ShouldBe(new Uri("http://ollama:11434/api/chat"));
        Should.Throw<InvalidOperationException>(() => AiMessageClassifier.At(null, null, "api/chat"));
    }

    [Fact]
    public async Task Jev_names_no_model_when_none_is_configured_either()
    {
        Answer("/v1/systemone", """{"answers":{"category":{"choice":"legitimate","probabilities":{"legitimate":0.9}},"impersonation":{"noul":0.1},"credential_request":{"noul":0.1}}}""");

        await Classifier.ClassifyAsync(new SpamHookConfig(AiProviderKind.TypeSafe, new Uri(_server.Url!), "", null), Phish, Ct);

        Sent().ContainsKey("model").ShouldBeFalse();
    }
}
