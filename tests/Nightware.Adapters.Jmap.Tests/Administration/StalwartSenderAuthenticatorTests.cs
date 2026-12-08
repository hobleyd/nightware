using System.Text.Json.Nodes;

using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Administration.Ai;

namespace Nightware.Adapters.Jmap.Tests.Administration;

public sealed class StalwartSenderAuthenticatorTests : IAsyncDisposable
{
    private static readonly InboundMessage Message =
        new("192.30.252.200", "noreply@github.com", ["alice@acme.example", "ALICE@acme.example"],
            [KeyValuePair.Create("From", " GitHub <noreply@github.com>\r\n"), KeyValuePair.Create("Subject", " Reset\r\n")], "body\r\n")
        {
            Helo = "out-20.smtp.github.com",
        };

    private readonly StalwartManagementTestHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ISenderAuthenticator Authenticator => _host.Get<ISenderAuthenticator>();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public void Is_registered_as_the_port() => Authenticator.ShouldBeOfType<StalwartSenderAuthenticator>();

    [Fact]
    public async Task Stalwarts_dmarc_check_runs_on_the_message_as_received() // answer as v1.1.0 gave it for a real GitHub address
    {
        _host.Stub("x:Action/set", """
            [["x:Action/set",{"accountId":"e","created":{"a":{"spfEhloResult":{"@type":"None"},"spfMailFromDomain":"github.com","spfMailFromResult":{"@type":"Pass"},
              "ipRevResult":{"@type":"Pass"},"dkimResults":{},"dkimPass":false,"arcResult":{"@type":"None"},"dmarcResult":{"@type":"Pass"},"dmarcPass":true,
              "dmarcPolicy":"quarantine","elapsed":207}}},"c0"]]
            """);

        SenderAuthentication auth = (await Authenticator.CheckAsync(Message, Ct)).Value;

        auth.ShouldBe(new SenderAuthentication("pass", "none", "pass"));
        auth.FromDomainVerified.ShouldBeTrue();
        JsonNode action = _host.Calls("x:Action/set").ShouldHaveSingleItem()[1]!["create"]!["a"]!;
        action["@type"]!.GetValue<string>().ShouldBe("TroubleshootDmarc");
        action["remoteIp"]!.GetValue<string>().ShouldBe("192.30.252.200");
        action["ehloDomain"]!.GetValue<string>().ShouldBe("out-20.smtp.github.com");
        action["mailFrom"]!.GetValue<string>().ShouldBe("noreply@github.com");
        action["spfMailFromDomain"]!.GetValue<string>().ShouldBe("github.com");
        action["message"]!.GetValue<string>().ShouldBe("From: GitHub <noreply@github.com>\r\nSubject: Reset\r\n\r\nbody\r\n");
        action["rcptTo"]!.AsObject().Select(static p => p.Key).ShouldBe(["alice@acme.example"]);
    }

    [Fact]
    public void Failures_read_as_their_authentication_results_word()
    {
        JsonObject result = JsonNode.Parse("""
            {"spfMailFromResult":{"details":null,"@type":"SoftFail"},"dkimResults":{"0":{"details":"Calculated body hash does not match signature hash","@type":"Neutral"}},
             "dkimPass":false,"dmarcResult":{"details":"Policy not aligned","@type":"Fail"},"dmarcPass":false,"dmarcPolicy":"quarantine"}
            """)!.AsObject();

        StalwartSenderAuthenticator.Read(result).ShouldBe(new SenderAuthentication("softfail", "neutral", "fail"));
        StalwartSenderAuthenticator.Read(JsonNode.Parse("""{"dkimPass":true,"dkimResults":{"0":{"@type":"Pass"}}}""")!.AsObject()).Dkim.ShouldBe("pass");
        StalwartSenderAuthenticator.Read([]).ShouldBe(new SenderAuthentication("none", "none", "none"));
    }

    [Fact]
    public async Task A_message_without_a_client_address_is_not_checked()
    {
        (await Authenticator.CheckAsync(Message with { ClientIp = null }, Ct)).IsSuccess.ShouldBeFalse();
        StalwartSenderAuthenticator.Request(Message with { ClientIp = "not-an-ip" }).ShouldBeNull();
        _host.Calls("x:Action/set").ShouldBeEmpty();
    }

    [Fact]
    public void Without_helo_or_envelope_sender_the_client_address_stands_in()
    {
        JsonObject action = StalwartSenderAuthenticator.Request(Message with { Helo = null, MailFrom = null })!;

        action["ehloDomain"]!.GetValue<string>().ShouldBe("192.30.252.200");
        action["spfMailFromDomain"]!.GetValue<string>().ShouldBe("192.30.252.200");
        action["mailFrom"]!.GetValue<string>().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_action_is_an_error()
    {
        _host.Stub("x:Action/set", """[["x:Action/set",{"notCreated":{"a":{"type":"forbidden"}}},"c0"]]""");

        (await Authenticator.CheckAsync(Message, Ct)).IsSuccess.ShouldBeFalse();
    }
}
