using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Mail.Rules;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Administration.Ai;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Nightware.Adapters.Jmap.Tests.Administration;

/// <summary>
/// <see cref="IMailboxJunkFiling"/>'s sweep against a WireMock Stalwart: which accounts it visits and what it reports. The
/// script write itself is <see cref="Nightware.Adapters.Jmap.Mail.Rules.NightwareSieve"/>'s, tested with the rule store.
/// </summary>
public sealed class StalwartJunkFilingTests : IAsyncDisposable
{
    private readonly StalwartManagementTestHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMailboxJunkFiling Filing => _host.Get<IMailboxJunkFiling>();

    public StalwartJunkFilingTests() =>
        _host.Server.Given(Request.Create().WithPath("/jmap/session").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(JmapTestHost.Session()));

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public void Is_registered_as_the_port() => Filing.ShouldBeOfType<StalwartJunkFiling>();

    [Fact]
    public async Task Mailboxes_with_their_own_filter_are_named_and_left_alone_and_shared_mailboxes_are_visited()
    {
        _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage(
            """{"id":"a1","@type":"User","name":"carol","emailAddress":"carol@acme.example"}""",
            """{"id":"g1","@type":"Group","name":"desk","emailAddress":"desk@acme.example"}""",
            """{"id":"x1","@type":"User","name":"no-address"}"""));
        _host.Stub("SieveScript/get", """[["SieveScript/get",{"accountId":"a1","state":"s","list":[{"id":"s1","name":"my-filter","blobId":"b1","isActive":true}],"notFound":[]},"c0"]]""");

        JunkFilingReport report = (await Filing.EnsureAllAsync(Ct)).Value;

        report.Ensured.ShouldBe(0);
        report.OwnFilter.ShouldBe(["carol@acme.example", "desk@acme.example"]);
        report.Failed.ShouldBeEmpty();
        _host.Calls("SieveScript/get").Select(c => c[1]!["accountId"]!.GetValue<string>()).ShouldBe(["a1", "g1"]);
        _host.Calls("SieveScript/set").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_mailbox_that_cannot_be_read_is_reported_as_failed_and_the_sweep_goes_on()
    {
        _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage(
            """{"id":"a1","@type":"User","name":"dan","emailAddress":"dan@acme.example"}""",
            """{"id":"a2","@type":"User","name":"erin","emailAddress":"erin@acme.example"}"""));
        _host.Stub("SieveScript/get", """[["error",{"type":"forbidden"},"c0"]]""");

        JunkFilingReport report = (await Filing.EnsureAllAsync(Ct)).Value;

        report.Failed.ShouldBe(["dan@acme.example", "erin@acme.example"]);
    }

    [Fact]
    public async Task An_active_script_that_already_files_junk_is_counted_and_not_rewritten()
    {
        _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage("""{"id":"a1","@type":"User","name":"fay","emailAddress":"fay@acme.example"}"""));
        _host.Stub("SieveScript/get", """[["SieveScript/get",{"accountId":"a1","state":"s","list":[{"id":"s1","name":"nightware-rules","blobId":"B1","isActive":true}],"notFound":[]},"c0"]]""");
        _host.Server.Given(Request.Create().WithPath("/jmap/download/a1/B1/nightware-rules").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/sieve").WithBody(SieveScriptWriter.Write(FilterState.Empty, null, "junk-id")));

        JunkFilingReport report = (await Filing.EnsureAllAsync(Ct)).Value;

        report.Ensured.ShouldBe(1);
        report.Written.ShouldBe(0);
        report.Failed.ShouldBeEmpty();
        _host.Calls("SieveScript/set").ShouldBeEmpty();
    }

    [Fact]
    public async Task Accounts_that_cannot_be_listed_are_an_error()
    {
        _host.Stub("x:Account/query", """[["error",{"type":"forbidden"},"c0"],["error",{"type":"forbidden"},"c1"]]""");

        (await Filing.EnsureAllAsync(Ct)).IsSuccess.ShouldBeFalse();
    }
}
