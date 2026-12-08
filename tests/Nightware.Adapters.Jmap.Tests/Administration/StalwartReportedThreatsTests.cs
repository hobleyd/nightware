using System.Text.Json.Nodes;

using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Nightware.Adapters.Jmap.Tests.Administration;

public sealed class StalwartReportedThreatsTests : IAsyncDisposable
{
    private const string Folders = """["Mailbox/get",{"accountId":"a1","state":"s","list":[{"id":"j","name":"Junk Mail","role":"junk"},{"id":"i","name":"Inbox","role":"inbox"},{"id":"f","name":"Scams","role":null},{"id":"s","name":"Sent","role":"sent"}],"notFound":[]},"c2"]""";

    /// <summary>Headers in the order Stalwart 1.1.0 stored a message delivered through the hook (verified 2026-12-08).</summary>
    private const string Delivered = """
        [{"name":"Delivered-To","value":" alice@acme.example"},{"name":"X-Spam-Status","value":" Yes"},{"name":"Received","value":" from mx.bulk.example"},
         {"name":"Authentication-Results","value":" mail.acme.example;\r\n\tspf=pass;\r\n\tdmarc=fail (p=reject) header.from=paypa1.example"},
         {"name":"Return-Path","value":" <bounce@bulk.example>"},{"name":"From","value":" PayPal <security@paypa1.example>"},
         {"name":"Authentication-Results","value":" forged; dmarc=pass"},
         {"name":"X-Nightware-AI","value":" phishing; p=0.97; junk=yes; dmarc=fail"}]
        """;

    private readonly StalwartManagementTestHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IReportedThreats Reports => _host.Get<IReportedThreats>();

    public StalwartReportedThreatsTests() =>
        _host.Server.Given(Request.Create().WithPath("/jmap/session").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(JmapTestHost.Session()));

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private void Accounts(params string[] accounts) => _host.Stub("x:Account/query", StalwartManagementTestHost.AccountPage(accounts));

    private void FoldersStub() => _host.Stub("Mailbox/get", "[" + Folders.Replace("c2", "c0", StringComparison.Ordinal) + "]");

    private const string Alice = """{"id":"a1","@type":"User","name":"alice","emailAddress":"alice@acme.example"}""";

    private const string Bob = """{"id":"b1","@type":"User","name":"bob","emailAddress":"bob@other.example"}""";

    private static List<EmailHeaderValue> Headers(params (string Name, string Value)[] headers) => [.. headers.Select(static h => new EmailHeaderValue(h.Name, h.Value))];

    [Fact]
    public void Is_registered_as_the_port() => Reports.ShouldBeOfType<StalwartReportedThreats>();

    [Fact]
    public async Task Marked_messages_are_listed_newest_first_with_what_the_server_recorded_on_delivery()
    {
        Accounts(Alice);
        _host.Stub("Email/query", $$$"""
            [["Email/query",{"accountId":"a1","ids":["e1","e2"],"position":0,"queryState":"q"},"c0"],
             ["Email/get",{"accountId":"a1","state":"s","list":[
               {"id":"e1","from":[{"name":"PayPal","email":"security@paypa1.example"}],"subject":"Limited","receivedAt":"2026-12-07T09:00:00Z","keywords":{"$phishing":true,"$seen":true},"mailboxIds":{"j":true},"messageId":["m1@paypa1.example"],"headers":{{{Delivered}}}},
               {"id":"e2","from":[{"name":null,"email":"x@bad.example"}],"subject":"Invoice","receivedAt":"2026-12-08T09:00:00Z","keywords":{"$malware":true},"mailboxIds":{"f":true}}],"notFound":[]},"c1"]]
            """);
        FoldersStub();

        ReportedThreats list = (await Reports.ListAsync(MailboxScope.All, 10, Ct)).Value;

        list.Reports.Select(static r => (r.Id, r.Category, r.Folder)).ShouldBe([("e2", ReportedThreat.Malware, "Scams"), ("e1", ReportedThreat.Phishing, "Junk Email")]);
        ReportedThreat phish = list.Reports[1];
        phish.InternetMessageId.ShouldBe("m1@paypa1.example");
        phish.EnvelopeDomain.ShouldBe("bulk.example");
        phish.Dmarc.ShouldBe("fail");
        phish.Verdict.ShouldBe(new FilterVerdict("phishing", 0.97, true));
        phish.SpamFlagged.ShouldBe(true);
        list.Reports[0].Verdict.ShouldBeNull();
        var filter = _host.Calls("Email/query").ShouldHaveSingleItem()[1]!["filter"]!;
        filter["conditions"]!.AsArray().Select(static c => c!["hasKeyword"]!.GetValue<string>()).ShouldBe(["$phishing", "$malware"]);
    }

    [Fact]
    public async Task Only_the_mailboxes_in_scope_are_read()
    {
        Accounts(Alice, Bob);
        _host.Stub("Email/query", """[["Email/query",{"ids":[]},"c0"],["Email/get",{"accountId":"a1","state":"s","list":[],"notFound":[]},"c1"]]""");

        await Reports.ListAsync(new MailboxScope(new HashSet<string> { "acme.example" }), 10, Ct);

        _host.Calls("Email/query").Select(static c => c[1]!["accountId"]!.GetValue<string>()).ShouldBe(["a1"]);
    }

    [Fact]
    public async Task The_list_is_cut_to_the_limit_and_says_so()
    {
        Accounts(Alice);
        _host.Stub("Email/query", $$$"""
            [["Email/query",{"accountId":"a1","ids":["e1","e2"],"position":0,"queryState":"q"},"c0"],
             ["Email/get",{"accountId":"a1","state":"s","list":[
               {"id":"e1","subject":"One","receivedAt":"2026-12-07T09:00:00Z","keywords":{"$phishing":true},"mailboxIds":{"j":true}},
               {"id":"e2","subject":"Two","receivedAt":"2026-12-08T09:00:00Z","keywords":{"$phishing":true},"mailboxIds":{"j":true}}],"notFound":[]},"c1"]]
            """);
        FoldersStub();

        ReportedThreats list = (await Reports.ListAsync(MailboxScope.All, 1, Ct)).Value;

        list.Reports.ShouldHaveSingleItem().Subject.ShouldBe("Two");
        list.Truncated.ShouldBeTrue();
    }

    [Fact]
    public async Task A_mailbox_that_cannot_be_read_is_named_and_the_rest_still_listed()
    {
        Accounts("""{"id":"a1","@type":"User","name":"dan","emailAddress":"dan@acme.example"}""", """{"id":"g1","@type":"Group","name":"desk","emailAddress":"desk@acme.example"}""");
        _host.Stub("Email/query", """[["error",{"type":"forbidden"},"c0"],["error",{"type":"forbidden"},"c1"],["error",{"type":"forbidden"},"c2"],["error",{"type":"forbidden"},"c3"]]""");

        ReportedThreats list = (await Reports.ListAsync(MailboxScope.All, 10, Ct)).Value;

        list.Reports.ShouldBeEmpty();
        list.Unreadable.ShouldBe(["dan@acme.example", "desk@acme.example"]);
    }

    private const string Carol = """{"id":"c1","@type":"User","name":"carol","emailAddress":"carol@acme.example"}""";

    private static readonly string NoHits = string.Join(',', Enumerable.Range(0, 6).Select(static i =>
        i % 2 == 0 ? $$"""["Email/query",{"ids":[]},"c{{i}}"]""" : $$"""["Email/get",{"accountId":"x","state":"s","list":[],"notFound":[]},"c{{i}}"]"""));

    [Fact]
    public async Task Several_mailboxes_are_searched_in_one_request_and_folders_are_read_only_for_hits()
    {
        Accounts(Alice, Bob, Carol);
        _host.Stub("Email/query", "[" + NoHits + "]");

        ReportedThreats list = (await Reports.ListAsync(MailboxScope.All, 10, Ct)).Value;

        list.Reports.ShouldBeEmpty();
        list.Unreadable.ShouldBeEmpty();
        _host.Bodies().Count(b => b["methodCalls"]![0]![0]!.GetValue<string>() == "Email/query").ShouldBe(1);
        _host.Calls("Email/query").Select(static c => c[1]!["accountId"]!.GetValue<string>()).ShouldBe(["a1", "b1", "c1"]);
        _host.Calls("Mailbox/get").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_lower_call_limit_spreads_the_mailboxes_over_more_requests()
    {
        _host.Server.Given(Request.Create().WithPath("/jmap/session").UsingGet()).AtPriority(-10)
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(JmapTestHost.Session(maxCallsInRequest: 2)));
        Accounts(Alice, Bob, Carol);
        _host.Stub("Email/query", "[" + NoHits + "]");

        await Reports.ListAsync(MailboxScope.All, 10, Ct);

        _host.Bodies().Count(b => b["methodCalls"]![0]![0]!.GetValue<string>() == "Email/query").ShouldBe(3);
    }

    [Fact]
    public async Task Accounts_that_cannot_be_listed_are_an_error()
    {
        _host.Stub("x:Account/query", """[["error",{"type":"forbidden"},"c0"],["error",{"type":"forbidden"},"c1"]]""");

        (await Reports.ListAsync(MailboxScope.All, 10, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task A_reported_message_is_read_in_full_with_its_links_and_an_unmarked_one_is_not_found()
    {
        Accounts(Alice);
        _host.Stub("Email/get", $$$"""
            [["Email/get",{"accountId":"a1","state":"s","list":[{"id":"e1","subject":"Limited","keywords":{"$phishing":true},"mailboxIds":{"j":true},
               "headers":{{{Delivered}}},"from":[{"name":"PayPal","email":"security@paypa1.example"}],
               "htmlBody":[{"partId":"2","type":"text/html"}],"textBody":[{"partId":"2","type":"text/html"}],
               "attachments":[{"partId":"3","name":"invoice.zip","type":"application/zip","size":120}],
               "bodyValues":{"2":{"value":"<p>Confirm at <a href=\"https://paypa1.example/login\">PayPal</a> https://bare.example/x</p>"} } }],"notFound":[]},"c0"],
             {{{Folders.Replace("c2", "c1", StringComparison.Ordinal)}}}]
            """);

        ReportedMessage message = (await Reports.GetAsync("ALICE@acme.example", "e1", Ct)).Value;

        message.Report.Verdict!.Category.ShouldBe("phishing");
        message.Links.Select(static l => (l.Text, l.Url)).ShouldBe([("PayPal", "https://paypa1.example/login"), ("", "https://bare.example/x")]);
        message.Attachments.ShouldBe([new ReportedAttachment("invoice.zip", "application/zip", 120)]);
        message.Headers[0].ShouldBe(KeyValuePair.Create("Delivered-To", "alice@acme.example"));
        var get = _host.Calls("Email/get").ShouldHaveSingleItem()[1]!;
        get["fetchHTMLBodyValues"]!.GetValue<bool>().ShouldBeTrue();

        _host.Stub("Email/get", $$$"""[["Email/get",{"accountId":"a1","state":"s","list":[{"id":"e1","keywords":{"$seen":true}}],"notFound":[]},"c0"],{{{Folders.Replace("c2", "c1", StringComparison.Ordinal)}}}]""", priority: 1);
        (await Reports.GetAsync("alice@acme.example", "e1", Ct)).Error!.Kind.ShouldBe(ErrorKind.NotFound);
        (await Reports.GetAsync("nobody@acme.example", "e1", Ct)).Error!.Kind.ShouldBe(ErrorKind.NotFound);
    }

    [Fact]
    public async Task The_original_downloads_as_stored()
    {
        Accounts(Alice);
        _host.Stub("Email/get", $$$"""[["Email/get",{"accountId":"a1","state":"s","list":[{"id":"e1","blobId":"B1","keywords":{"$malware":true}}],"notFound":[]},"c0"],{{{Folders.Replace("c2", "c1", StringComparison.Ordinal)}}}]""");
        _host.Server.Given(Request.Create().WithPath("/jmap/download/a1/B1/message.eml").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "message/rfc822").WithBody("From: x\r\n\r\nbody"));

        byte[] raw = (await Reports.DownloadAsync("alice@acme.example", "e1", Ct)).Value;

        System.Text.Encoding.ASCII.GetString(raw).ShouldBe("From: x\r\n\r\nbody");
    }

    [Fact]
    public async Task Copies_are_found_by_message_id_or_exact_sender_and_subject_and_only_inbox_and_other_folders_move()
    {
        Accounts(Alice);
        _host.Stub("Email/query", $$$"""
            [["Email/query",{"accountId":"a1","ids":["e1","e2","e3","e4","e5"]},"c0"],
             ["Email/get",{"accountId":"a1","state":"s","list":[
               {"id":"e1","from":[{"email":"x@paypa1.example"}],"subject":"Other","messageId":["m1@paypa1.example"],"mailboxIds":{"i":true}},
               {"id":"e2","from":[{"email":"X@paypa1.example"}],"subject":"Pay now","messageId":["m2"],"mailboxIds":{"f":true}},
               {"id":"e3","from":[{"email":"x@paypa1.example"}],"subject":"Pay now!","messageId":["m3"],"mailboxIds":{"i":true}},
               {"id":"e4","from":[{"email":"x@paypa1.example"}],"subject":"Pay now","messageId":["m4"],"mailboxIds":{"j":true}},
               {"id":"e5","from":[{"email":"x@paypa1.example"}],"subject":"Pay now","messageId":["m5"],"mailboxIds":{"s":true}}],"notFound":[]},"c1"]]
            """);
        FoldersStub();
        var match = new CampaignMatch { InternetMessageId = "m1@paypa1.example", FromAddress = "x@paypa1.example", Subject = "Pay now", Around = DateTimeOffset.UtcNow };

        CampaignCopies copies = (await Reports.FindAsync(match, MailboxScope.All, Ct)).Value;

        copies.Copies.Select(static c => (c.Id, c.Folder, c.Movable)).ShouldBe(
            [("e1", "Inbox", true), ("e2", "Scams", true), ("e4", "Junk Email", false), ("e5", "Sent Items", false)], ignoreOrder: true);
        copies.Movable.ShouldBe(2);
        copies.Mailboxes.ShouldBe(1);
        var filter = _host.Calls("Email/query").ShouldHaveSingleItem()[1]!["filter"]!;
        filter["from"]!.GetValue<string>().ShouldBe("x@paypa1.example");
        filter["after"].ShouldNotBeNull();
        filter["subject"].ShouldBeNull();
    }

    [Theory]
    [InlineData("x@paypa1.example", true)]
    [InlineData("x@mail.paypa1.example", true)]
    [InlineData("x@notpaypa1.example", false)]
    public void A_domain_match_is_label_wise(string from, bool copy) =>
        StalwartReportedThreats.IsCopy(CampaignMatch.Domain("paypa1.example"), new Email { From = [new EmailAddressValue(null, from)] }).ShouldBe(copy);

    [Fact]
    public void A_domain_search_is_the_last_week_of_its_mail()
    {
        var now = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

        EmailFilter filter = StalwartReportedThreats.Filter(CampaignMatch.Domain("paypa1.example"), now);

        filter.From.ShouldBe("paypa1.example");
        filter.After.ShouldBe(now - CampaignMatch.Window);
        StalwartReportedThreats.Filter(new CampaignMatch { InternetMessageId = "m" }, now).Header.ShouldBe(["Message-ID", "m"]);
        EmailFilter near = StalwartReportedThreats.Filter(new CampaignMatch { InternetMessageId = "m", FromAddress = "x@y.example", Around = now }, now);
        (near.From, near.After, near.Before).ShouldBe(("x@y.example", now - CampaignMatch.Window, now + CampaignMatch.Window));
    }

    [Fact]
    public async Task Moving_puts_each_copy_in_its_mailboxs_junk_and_reports_mailboxes_that_failed()
    {
        Accounts(Alice, Bob);
        _host.StubWhen("Mailbox/get", "\"a1\"", """[["Mailbox/get",{"accountId":"a1","state":"s","list":[{"id":"j","role":"junk"}],"notFound":[]},"c0"]]""");
        _host.StubWhen("Mailbox/get", "\"b1\"", """[["Mailbox/get",{"accountId":"b1","state":"s","list":[{"id":"x","role":"inbox"}],"notFound":[]},"c0"]]""");
        _host.Stub("Email/set", """[["Email/set",{"accountId":"a1","oldState":"1","newState":"2","updated":{"e1":null,"e2":null}},"c0"]]""");

        CampaignRemoval removal = (await Reports.MoveToJunkAsync(
        [
            new CampaignCopy("alice@acme.example", "e1", null, null, null, "Inbox", true),
            new CampaignCopy("alice@acme.example", "e2", null, null, null, "Inbox", true),
            new CampaignCopy("bob@other.example", "e9", null, null, null, "Inbox", true),
        ], Ct)).Value;

        removal.Moved.ShouldBe(2);
        removal.Failed.ShouldBe(["bob@other.example"]);
        JsonNode update = _host.Calls("Email/set").ShouldHaveSingleItem()[1]!["update"]!;
        update["e1"]!.ToJsonString().ShouldBe("""{"mailboxIds":{"j":true}}""");
    }

    [Fact]
    public void Verdict_dmarc_and_envelope_come_from_the_right_header_instances()
    {
        var headers = Headers(
            ("Authentication-Results", " mail; dmarc=PASS header.from=x"), ("Return-Path", " <>"),
            ("Authentication-Results", " forged; dmarc=fail"), ("X-Nightware-AI", " legitimate; p=0.99; junk=no"), ("X-Nightware-AI", " bulk_spam; junk=yes"));

        StalwartReportedThreats.Dmarc(headers).ShouldBe("pass");
        StalwartReportedThreats.ReturnPath(headers).ShouldBeNull();
        StalwartReportedThreats.Verdict(headers).ShouldBe(new FilterVerdict("bulk_spam", null, true));
        StalwartReportedThreats.Verdict(Headers(("X-Nightware-AI", " "))).ShouldBeNull();
        StalwartReportedThreats.Dmarc([]).ShouldBeNull();
        StalwartReportedThreats.SpamFlagged(Headers(("X-Spam-Status", " Yes"), ("X-Spam-Status", " No"))).ShouldBe(true);
        StalwartReportedThreats.SpamFlagged(Headers(("X-Spam-Status", " No, score=1.2"))).ShouldBe(false);
        StalwartReportedThreats.SpamFlagged(Headers(("X-Spam-Status", " maybe"))).ShouldBeNull();
        StalwartReportedThreats.SpamFlagged([]).ShouldBeNull();
    }

    [Fact]
    public void Html_shown_as_text_keeps_its_lines()
    {
        StalwartReportedThreats.Tidy(StalwartReportedThreats.HtmlToText("<p>Dear   customer,</p><p>Pay&nbsp;now</p><br><br><br>Bye")).ShouldBe("Dear customer,\nPay now\n\nBye");
    }
}
