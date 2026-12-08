using System.Net;

using Nightware.Admin.Pages.Phishing;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Tests.Pages;

public sealed class PhishingActionPageTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);

    private static readonly ReportedThreat Phish = new("alice@acme.example", "e1", ReportedThreat.Phishing, "PayPal", "security@paypa1.example", "Account limited", Monday, "Junk Email")
    {
        InternetMessageId = "m1@paypa1.example",
        Dmarc = "fail",
    };

    private static readonly ReportedMessage Message = new(
        Phish,
        [KeyValuePair.Create("Return-Path", "<bounce@bulk.example>"), KeyValuePair.Create("Subject", "Account limited")],
        [new ReportedLink("PayPal", "https://paypa1.example/login")],
        "<script>alert(1)</script> Confirm your card")
    {
        Attachments = [new ReportedAttachment("invoice.zip", "application/zip", 120)],
    };

    private readonly ConsoleHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public async Task The_details_show_links_inert_and_text_escaped_and_the_original_downloads_as_an_attachment()
    {
        _host.ReportedThreats.GetAsync("alice@acme.example", "e1", Arg.Any<CancellationToken>()).Returns(Message);
        _host.ReportedThreats.DownloadAsync("alice@acme.example", "e1", Arg.Any<CancellationToken>()).Returns("From: x\r\n\r\nbody"u8.ToArray());
        HttpClient client = _host.ClientAs(ConsoleHost.EntityAdmin);

        string html = await client.GetStringAsync("/phishing/message?mailbox=alice@acme.example&id=e1", Ct);

        html.ShouldContain("hxxps://paypa1[.]example/login");
        html.ShouldNotContain("href=\"https://paypa1.example");
        html.ShouldContain("&lt;script&gt;alert(1)&lt;/script&gt;");
        html.ShouldContain("invoice.zip");
        html.ShouldContain("Return-Path");

        using HttpResponseMessage download = await client.GetAsync("/phishing/message?handler=Download&mailbox=alice@acme.example&id=e1", Ct);
        download.StatusCode.ShouldBe(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.ShouldBe("message/rfc822");
        download.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        (await download.Content.ReadAsStringAsync(Ct)).ShouldBe("From: x\r\n\r\nbody");

        using HttpResponseMessage elsewhere = await client.GetAsync("/phishing/message?mailbox=bob@other.example&id=e1", Ct);
        elsewhere.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_message_that_is_no_longer_a_report_is_not_found()
    {
        _host.ReportedThreats.GetAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.NotFound("gone"));

        using HttpResponseMessage gone = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetAsync("/phishing/message?mailbox=alice@acme.example&id=e1", Ct);

        gone.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Copies_are_listed_and_moving_them_needs_a_tick_then_finds_them_again()
    {
        _host.ReportedThreats.GetAsync("alice@acme.example", "e1", Arg.Any<CancellationToken>()).Returns(Message);
        _host.ReportedThreats.FindAsync(default!, default!, Ct).ReturnsForAnyArgs(new CampaignCopies(
        [
            new CampaignCopy("bob@acme.example", "e7", "security@paypa1.example", "Account limited", Monday, "Inbox", true),
            new CampaignCopy("alice@acme.example", "e1", "security@paypa1.example", "Account limited", Monday, "Junk Email", false),
        ], []));
        _host.ReportedThreats.MoveToJunkAsync(default!, Ct).ReturnsForAnyArgs(new CampaignRemoval(1, []));
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);
        const string Page = "/phishing/remove?mailbox=alice@acme.example&id=e1";

        string html = await client.GetStringAsync(Page, Ct);
        html.ShouldContain("Move 1 message in 1 mailbox to Junk");
        html.ShouldContain("bob@acme.example");

        using HttpResponseMessage unticked = await ConsoleHost.PostFormAsync(client, Page, Page, new Dictionary<string, string> { ["mailbox"] = "alice@acme.example", ["id"] = "e1" });
        (await unticked.Content.ReadAsStringAsync(Ct)).ShouldContain("Tick the box");
        await _host.ReportedThreats.DidNotReceiveWithAnyArgs().MoveToJunkAsync(default!, Ct);

        using HttpResponseMessage moved = await ConsoleHost.PostFormAsync(client, Page, Page, new Dictionary<string, string> { ["mailbox"] = "alice@acme.example", ["id"] = "e1", ["confirm"] = "true" });
        moved.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        moved.Headers.Location!.OriginalString.ShouldBe("/phishing");
        await _host.ReportedThreats.Received(1).MoveToJunkAsync(Arg.Is<IReadOnlyList<CampaignCopy>>(c => c.Single().Id == "e7"), Arg.Any<CancellationToken>());
        await _host.ReportedThreats.Received().FindAsync(
            Arg.Is<CampaignMatch>(m => m.InternetMessageId == "m1@paypa1.example" && m.FromAddress == "security@paypa1.example"), Arg.Any<MailboxScope>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_domain_search_lists_its_last_week()
    {
        _host.ReportedThreats.FindAsync(default!, default!, Ct).ReturnsForAnyArgs(new CampaignCopies([], ["dan@acme.example"]));

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/phishing/remove?domain=Paypa1.example", Ct);

        html.ShouldContain("Mail from paypa1.example and its subdomains received in the last week");
        html.ShouldContain("Nothing found.");
        html.ShouldContain("could not be searched: dan@acme.example");
    }

    [Fact]
    public async Task A_whole_own_domain_is_refused_before_anything_is_searched()
    {
        using HttpResponseMessage page = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetAsync("/phishing/remove?domain=acme.example", Ct);

        (await page.Content.ReadAsStringAsync(Ct)).ShouldContain("one of your own mail domains");
        await _host.ReportedThreats.DidNotReceiveWithAnyArgs().FindAsync(default!, default!, Ct);
    }

    [Fact]
    public void The_notice_counts_and_names_failures()
    {
        RemoveModel.RemovedNotice(new CampaignRemoval(1, [])).ShouldBe("1 message was moved to Junk.");
        RemoveModel.RemovedNotice(new CampaignRemoval(3, ["bob@acme.example"])).ShouldBe("3 messages were moved to Junk. These mailboxes could not be changed; try again: bob@acme.example");
    }
}
