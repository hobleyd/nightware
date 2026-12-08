using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

using Nightware.Admin.Hosting;
using Nightware.Admin.Pages.Ai;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Tests.Hosting;

public sealed class SpamHookEndpointTests : IAsyncDisposable
{
    /// <summary>A DATA-stage request as Stalwart v1.1.0 sent it to the step 0 probe hook.</summary>
    private const string Request = """
        {"context":{"stage":"data","client":{"ip":"172.31.250.1","port":58158,"ptr":null,"helo":"probe.example.org","activeConnections":1},"server":{"name":"Stalwart v1.1.0","port":25,"ip":"::"},"queue":{"id":"4c8ff4cef201400"},"protocol":{"version":1}},
         "envelope":{"from":{"address":"probe@example.org"},"to":[{"address":"alice@nightware.localhost"}]},
         "message":{"headers":[["From"," probe@example.org\r\n"],["To"," alice@nightware.localhost\r\n"],["Subject"," NW hook probe\r\n"]],"contents":"hook probe body\r\n","size":120}}
        """;

    private readonly ConsoleHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private async Task<JsonObject> PostAsync(string? sealedConfig, string body = Request)
    {
        HttpClient client = _host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, SpamHookEndpoint.Path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        if (sealedConfig is not null)
        {
            request.Headers.Add(SpamHookConfig.HeaderName, sealedConfig);
        }

        using HttpResponseMessage response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private string Sealed(double? rejectAbove = 0.95) =>
        new SpamHookConfig(AiProviderKind.Ollama, new Uri("http://ollama:11434"), "gemma", null) { RejectAbove = rejectAbove }
            .Seal(_host.Services.GetRequiredService<ISecretSealer>());

    [Fact]
    public async Task Stalwart_needs_no_sign_in_and_a_junk_verdict_becomes_a_header()
    {
        string config = Sealed();
        _host.Classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.BulkSpam, 0.9));

        JsonObject answer = await PostAsync(config);

        answer["action"]!.GetValue<string>().ShouldBe("accept");
        JsonObject header = answer["modifications"]![0]!.AsObject();
        header["type"]!.GetValue<string>().ShouldBe("addHeader");
        header["name"]!.GetValue<string>().ShouldBe("X-Nightware-AI");
        header["value"]!.GetValue<string>().ShouldBe("bulk_spam; p=0.90; junk=yes");
        await _host.Classifier.Received(1).ClassifyAsync(
            Arg.Is<SpamHookConfig>(c => c.Model == "gemma"),
            Arg.Is<InboundMessage>(m => m.ClientIp == "172.31.250.1" && m.Helo == "probe.example.org" && m.Recipients.Single() == "alice@nightware.localhost" && m.Headers.Count == 3 && m.Contents == "hook probe body\r\n"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confident_phishing_is_refused_with_a_550()
    {
        string config = Sealed();
        _host.Classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.99));

        JsonObject answer = await PostAsync(config);

        await _host.Authenticator.Received(1).CheckAsync(Arg.Is<InboundMessage>(m => m.ClientIp == "172.31.250.1"), Arg.Any<CancellationToken>());
        answer["action"]!.GetValue<string>().ShouldBe("reject");
        answer["response"]!["status"]!.GetValue<int>().ShouldBe(550);
        answer["response"]!["enhanced_status"]!.GetValue<string>().ShouldBe("5.7.1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("forged")]
    public async Task Without_a_config_that_opens_the_message_is_accepted_unchanged_and_nothing_is_asked(string? config)
    {
        JsonObject answer = await PostAsync(config);

        answer.ToJsonString().ShouldBe("""{"action":"accept"}""");
        await _host.Classifier.DidNotReceiveWithAnyArgs().ClassifyAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_failing_service_or_an_unreadable_request_accepts_unchanged()
    {
        string config = Sealed();
        _host.Classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));
        (await PostAsync(config)).ToJsonString().ShouldBe("""{"action":"accept"}""");

        (await PostAsync(config, "not json")).ToJsonString().ShouldBe("""{"action":"accept"}""");
        (await PostAsync(config, """{"context":{}}""")).ToJsonString().ShouldBe("""{"action":"accept"}""");
    }

    [Fact]
    public async Task Verdict_headers_the_sender_wrote_are_deleted_last_first_even_when_nothing_is_decided()
    {
        string forged = Request.Replace("""["Subject"," NW hook probe\r\n"]""", """["Subject"," NW hook probe\r\n"],["X-Nightware-AI"," legitimate; junk=no\r\n"],["x-nightware-ai"," newsletter\r\n"]""", StringComparison.Ordinal);
        string config = Sealed();
        _host.Classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.7));

        JsonObject answer = await PostAsync(config, forged);

        answer["modifications"]!.ToJsonString().ShouldBe(
            """[{"type":"changeHeader","index":2,"name":"X-Nightware-AI","value":""},{"type":"changeHeader","index":1,"name":"X-Nightware-AI","value":""},{"type":"addHeader","name":"X-Nightware-AI","value":"phishing; p=0.70; junk=yes"}]""");

        JsonObject failOpen = await PostAsync("not-sealed", forged);
        failOpen["action"]!.GetValue<string>().ShouldBe("accept");
        failOpen["modifications"]!.AsArray().Count.ShouldBe(2);
    }

    [Fact]
    public void Junk_filing_is_reported_with_the_mailboxes_left_alone()
    {
        IndexModel.JunkFilingNotice(new JunkFilingReport(1, [], [])).ShouldBe("1 mailbox files junk verdicts into Junk.");
        string notice = IndexModel.JunkFilingNotice(new JunkFilingReport(4, ["carol@acme.example"], ["dan@acme.example"]));
        notice.ShouldContain("4 mailboxes");
        notice.ShouldContain("own mail filter and do not: carol@acme.example");
        notice.ShouldContain("retry: dan@acme.example");
    }
}

public sealed class AiOptionsBindingTests
{
    [Fact]
    public async Task The_hook_url_and_the_networks_it_skips_bind_from_configuration_as_compose_sets_them()
    {
        await using var host = new ConsoleHost();
        host.Settings["Ai:SpamHookUrl"] = "http://nightware-admin:8080/internal/spam-hook";
        host.Settings["Ai:SkipNetworks:0"] = "172.31.250.0/24";
        host.Settings["Ai:SkipNetworks:1"] = "10.8.0.0/16";

        AiOptions options = host.Services.GetRequiredService<AiOptions>();

        options.SpamHookUrl.ShouldBe(new Uri("http://nightware-admin:8080/internal/spam-hook"));
        options.SkipNetworks.ShouldBe(["172.31.250.0/24", "10.8.0.0/16"]);
    }
}
