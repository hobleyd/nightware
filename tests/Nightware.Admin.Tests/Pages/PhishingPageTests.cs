using System.Net;

using Nightware.Admin.Pages.Phishing;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Tests.Pages;

public sealed class PhishingPageTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);

    private static readonly ReportedThreat Phish = new("alice@acme.example", "e1", ReportedThreat.Phishing, "PayPal", "security@paypa1.example", "Account limited", Monday, "Junk Email")
    {
        EnvelopeDomain = "bulk.example",
        Verdict = new FilterVerdict("legitimate", 0.99, false),
        Dmarc = "none",
        InternetMessageId = "m1@paypa1.example",
    };

    private readonly ConsoleHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private void Lists(params ReportedThreat[] reports) =>
        _host.ReportedThreats.ListAsync(default!, default, Ct).ReturnsForAnyArgs(new ReportedThreats(reports, [], false));

    [Fact]
    public async Task Global_admins_see_campaigns_impersonation_filter_misses_and_blocks()
    {
        _host.ReportedThreats.ListAsync(default!, default, Ct).ReturnsForAnyArgs(new ReportedThreats(
        [
            Phish,
            new ReportedThreat("bob@acme.example", "e2", ReportedThreat.Malware, null, "x@paypa1.example", null, Monday.AddHours(-1), null) { Verdict = new FilterVerdict("malware", 0.9, true) },
            new ReportedThreat("carol@acme.example", "e3", ReportedThreat.Phishing, "CEO", "ceo@acme.example", "Wire transfer", Monday, "Junk Email") { Dmarc = "fail" },
        ], ["dan@acme.example"], true));
        _host.BlockedSenders.ListAsync(Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<BlockedSender>>.Success([new BlockedSender("worse.example")]));

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/phishing", Ct);

        html.ShouldContain("Sent as your own domains");
        html.ShouldContain("Wire transfer");
        html.ShouldContain("Some senders reached more than one mailbox");
        html.ShouldContain("Block bulk.example");
        html.ShouldContain("AI: legitimate 0.99 (let through)");
        html.ShouldContain("AI: malware 0.90");
        html.ShouldContain("Not recorded");
        html.ShouldContain("1 of them reached the inbox");
        html.ShouldContain("href=\"/phishing/message?mailbox=alice@acme.example&amp;id=e1\"");
        html.ShouldContain("href=\"/phishing/remove?domain=paypa1.example\"");
        html.ShouldContain("worse.example");
        html.ShouldContain("could not be read, so their reports are missing: dan@acme.example");
        html.ShouldContain("Only the newest 500 reports are listed.");
    }

    [Fact]
    public async Task Entity_admins_see_their_reports_but_not_the_block_list()
    {
        Lists(Phish, Phish with { Mailbox = "bob@other.example", Subject = "Elsewhere" });

        string html = await _host.ClientAs(ConsoleHost.EntityAdmin).GetStringAsync("/phishing", Ct);

        html.ShouldContain("Account limited");
        html.ShouldNotContain("Elsewhere");
        html.ShouldContain("You see the mailboxes on your entities");
        html.ShouldNotContain("Blocked senders");
        html.ShouldNotContain("Block bulk.example");
        await _host.ReportedThreats.Received(1).ListAsync(Arg.Is<MailboxScope>(s => s.IsAll), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Blocking_and_unblocking_post_and_come_back_with_a_notice()
    {
        Lists(Phish);
        _host.BlockedSenders.BlockAsync(default!, Ct).ReturnsForAnyArgs(Result.Success());
        _host.BlockedSenders.UnblockAsync(default!, Ct).ReturnsForAnyArgs(Result.Success());
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage blocked = await ConsoleHost.PostFormAsync(client, "/phishing", "/phishing?handler=Block", new Dictionary<string, string> { ["domain"] = "Bulk.Example" });
        blocked.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        await _host.BlockedSenders.Received(1).BlockAsync("bulk.example", Arg.Any<CancellationToken>());

        using HttpResponseMessage own = await ConsoleHost.PostFormAsync(client, "/phishing", "/phishing?handler=Block", new Dictionary<string, string> { ["domain"] = "acme.example" });
        own.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await own.Content.ReadAsStringAsync(Ct)).ShouldContain("cannot be blocked");

        using HttpResponseMessage unblocked = await ConsoleHost.PostFormAsync(client, "/phishing", "/phishing?handler=Unblock", new Dictionary<string, string> { ["domain"] = "bulk.example" });
        unblocked.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        await _host.BlockedSenders.Received(1).UnblockAsync("bulk.example", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task With_no_reports_it_says_so_and_the_nav_links_here()
    {
        Lists();

        string html = await _host.ClientAs(ConsoleHost.EntityAdmin).GetStringAsync("/phishing", Ct);

        html.ShouldContain("No messages have been reported as phishing or malware.");
        html.ShouldContain("href=\"/phishing\"");
    }

    [Fact]
    public async Task Pages_hold_fifty_reports()
    {
        Lists([.. Enumerable.Range(0, 60).Select(i => Phish with { Id = "e" + i, Subject = "Subject " + i })]);

        string second = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/phishing?p=2", Ct);

        second.ShouldContain("Subject 55");
        second.ShouldNotContain(">Subject 5<");
    }

    [Fact]
    public void Senders_verdicts_and_times_read_as_people_expect()
    {
        IndexModel.Sender(Phish with { FromAddress = null }).ShouldBe("PayPal");
        IndexModel.Sender(Phish with { FromName = null, FromAddress = null }).ShouldBe("(no sender)");
        IndexModel.Verdict(Phish with { Verdict = new FilterVerdict("bulk_spam", null, true) }).ShouldBe("AI: bulk spam");
        IndexModel.Verdict(Phish with { Verdict = null, SpamFlagged = true }).ShouldBe("Mail server: spam");
        IndexModel.Verdict(Phish with { SpamFlagged = false }).ShouldBe("Mail server: not spam; AI: legitimate 0.99 (let through)");
        IndexModel.Verdict(Phish with { Verdict = null }).ShouldBe("Not recorded");
        IndexModel.When(null).ShouldBe("—");
        IndexModel.When(Monday).ShouldBe("7 Dec 2026 09:30 UTC");
    }
}
