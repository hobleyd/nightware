using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Administration.Phishing;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Nightware.Adapters.Jmap.Tests.Administration;

public sealed class StalwartReportedThreatsTests : IAsyncDisposable
{
    private const string Folders = """["Mailbox/get",{"accountId":"a1","state":"s","list":[{"id":"j","name":"Junk Mail","role":"junk"},{"id":"f","name":"Scams","role":null}],"notFound":[]},"c2"]""";

    private readonly StalwartManagementTestHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IReportedThreats Reports => _host.Get<IReportedThreats>();

    public StalwartReportedThreatsTests() =>
        _host.Server.Given(Request.Create().WithPath("/jmap/session").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(JmapTestHost.Session()));

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public void Is_registered_as_the_port() => Reports.ShouldBeOfType<StalwartReportedThreats>();

    [Fact]
    public async Task Marked_messages_are_listed_newest_first_with_their_folder()
    {
        _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage("""{"id":"a1","@type":"User","name":"alice","emailAddress":"alice@acme.example"}"""));
        _host.Stub("Email/query", $$$"""
            [["Email/query",{"accountId":"a1","ids":["e1","e2"],"position":0,"queryState":"q"},"c0"],
             ["Email/get",{"accountId":"a1","state":"s","list":[
               {"id":"e1","from":[{"name":"PayPal","email":"security@paypa1.example"}],"subject":"Limited","receivedAt":"2026-12-07T09:00:00Z","keywords":{"$phishing":true,"$seen":true},"mailboxIds":{"j":true}},
               {"id":"e2","from":[{"name":null,"email":"x@bad.example"}],"subject":"Invoice","receivedAt":"2026-12-08T09:00:00Z","keywords":{"$malware":true},"mailboxIds":{"f":true}}],"notFound":[]},"c1"],
             {{{Folders}}}]
            """);

        ReportedThreats list = (await Reports.ListAsync(10, Ct)).Value;

        list.Reports.ShouldBe(
        [
            new ReportedThreat("alice@acme.example", ReportedThreat.Malware, null, "x@bad.example", "Invoice", new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero), "Scams"),
            new ReportedThreat("alice@acme.example", ReportedThreat.Phishing, "PayPal", "security@paypa1.example", "Limited", new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero), "Junk Email"),
        ]);
        list.Truncated.ShouldBeFalse();
        var filter = _host.Calls("Email/query").ShouldHaveSingleItem()[1]!["filter"]!;
        filter["operator"]!.GetValue<string>().ShouldBe("OR");
        filter["conditions"]!.AsArray().Select(static c => c!["hasKeyword"]!.GetValue<string>()).ShouldBe(["$phishing", "$malware"]);
    }

    [Fact]
    public async Task The_list_is_cut_to_the_limit_and_says_so()
    {
        _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage("""{"id":"a1","@type":"User","name":"alice","emailAddress":"alice@acme.example"}"""));
        _host.Stub("Email/query", $$$"""
            [["Email/query",{"accountId":"a1","ids":["e1","e2"],"position":0,"queryState":"q"},"c0"],
             ["Email/get",{"accountId":"a1","state":"s","list":[
               {"id":"e1","subject":"One","receivedAt":"2026-12-07T09:00:00Z","keywords":{"$phishing":true},"mailboxIds":{"j":true}},
               {"id":"e2","subject":"Two","receivedAt":"2026-12-08T09:00:00Z","keywords":{"$phishing":true},"mailboxIds":{"j":true}}],"notFound":[]},"c1"],
             {{{Folders}}}]
            """);

        ReportedThreats list = (await Reports.ListAsync(1, Ct)).Value;

        list.Reports.ShouldHaveSingleItem().Subject.ShouldBe("Two");
        list.Truncated.ShouldBeTrue();
    }

    [Fact]
    public async Task A_mailbox_that_cannot_be_read_is_named_and_the_rest_still_listed()
    {
        _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage(
            """{"id":"a1","@type":"User","name":"dan","emailAddress":"dan@acme.example"}""",
            """{"id":"g1","@type":"Group","name":"desk","emailAddress":"desk@acme.example"}"""));
        _host.Stub("Email/query", """[["error",{"type":"forbidden"},"c0"],["error",{"type":"forbidden"},"c1"],["error",{"type":"forbidden"},"c2"]]""");

        ReportedThreats list = (await Reports.ListAsync(10, Ct)).Value;

        list.Reports.ShouldBeEmpty();
        list.Unreadable.ShouldBe(["dan@acme.example", "desk@acme.example"]);
    }

    [Fact]
    public async Task Accounts_that_cannot_be_listed_are_an_error()
    {
        _host.Stub("x:Account/query", """[["error",{"type":"forbidden"},"c0"],["error",{"type":"forbidden"},"c1"]]""");

        (await Reports.ListAsync(10, Ct)).IsSuccess.ShouldBeFalse();
    }
}
