using System.Net;

using Nightware.Admin.Pages.Phishing;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration.Phishing;

namespace Nightware.Admin.Tests.Pages;

public sealed class PhishingPageTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);

    private readonly ConsoleHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task Global_admins_see_campaigns_and_each_report_and_entity_admins_are_refused()
    {
        _host.ReportedThreats.ListAsync(ListReportedThreats.Limit, Arg.Any<CancellationToken>()).Returns(new ReportedThreats(
        [
            new ReportedThreat("alice@acme.example", ReportedThreat.Phishing, "PayPal", "security@paypa1.example", "Account limited", Monday, "Junk Email"),
            new ReportedThreat("bob@acme.example", ReportedThreat.Malware, null, "x@paypa1.example", null, Monday.AddHours(-1), null),
        ], ["dan@acme.example"], true));

        using HttpResponseMessage denied = await _host.ClientAs(ConsoleHost.EntityAdmin).GetAsync("/phishing", Ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/phishing", Ct);

        html.ShouldContain("Phishing reports");
        html.ShouldContain("paypa1.example");
        html.ShouldContain("Some senders reached more than one mailbox");
        html.ShouldContain("PayPal &lt;security@paypa1.example&gt;");
        html.ShouldContain("Account limited");
        html.ShouldContain("(no subject)");
        html.ShouldContain("Malware");
        html.ShouldContain("7 Dec 2026 09:30 UTC");
        html.ShouldContain("could not be read, so their reports are missing: dan@acme.example");
        html.ShouldContain("Only the newest 500 reports are listed.");
    }

    [Fact]
    public async Task With_no_reports_it_says_so_and_the_nav_links_here()
    {
        _host.ReportedThreats.ListAsync(default, Ct).ReturnsForAnyArgs(ReportedThreats.Empty);

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/phishing", Ct);

        html.ShouldContain("No messages have been reported as phishing or malware.");
        html.ShouldContain("href=\"/phishing\"");
    }

    [Fact]
    public void Senders_and_times_read_as_people_expect()
    {
        IndexModel.Sender(new ReportedThreat("a", "phishing", "Name", null, null, null, null)).ShouldBe("Name");
        IndexModel.Sender(new ReportedThreat("a", "phishing", null, null, null, null, null)).ShouldBe("(no sender)");
        IndexModel.When(null).ShouldBe("—");
    }
}
