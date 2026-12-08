using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class ListReportedThreatsTests
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private readonly AdminTestBed _bed = new();
    private readonly IReportedThreats _reports = Substitute.For<IReportedThreats>();
    private readonly ReportedThreatsCache _cache;

    public ListReportedThreatsTests()
    {
        _cache = new ReportedThreatsCache(_bed.Time);
        _bed.Entities.ListAsync(Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<Entity>>.Success([AdminTestBed.AcmeEntity, AdminTestBed.OtherEntity]));
        _reports.ListAsync(default!, default, default).ReturnsForAnyArgs(new ReportedThreats([Report("alice@acme.example", "ceo@acme.example") with { Dmarc = "fail" }], [], false));
    }

    private static CancellationToken Ct => AdminTestBed.Ct;

    private ReadReportedThreats Read => new(_reports, _bed.Entities, _cache, _bed.Time);

    private ListReportedThreats List => new(_bed.Actor, new PhishingScope(_bed.Actor, _bed.Entities), Read, _cache, _bed.Audit);

    internal static ReportedThreat Report(string mailbox, string? from, int hour = 0) =>
        new(mailbox, "e1", ReportedThreat.Phishing, null, from, "Pay now", Monday.AddHours(hour), "Junk Email");

    [Fact]
    public async Task The_shared_list_is_read_once_while_fresh_and_each_look_is_audited()
    {
        _bed.ActAsGlobal();

        ReportedThreats first = (await List.ExecuteAsync(false, Ct)).Value;
        await List.ExecuteAsync(false, Ct);

        first.ReadAt.ShouldBe(_bed.Time.GetUtcNow());
        await _reports.Received(1).ListAsync(Arg.Is<MailboxScope>(s => s.IsAll), ReadReportedThreats.ReadLimit, Arg.Any<CancellationToken>());
        _bed.Audit.Events.Count(e => e.Action == "phishing.viewed").ShouldBe(2);
        _bed.Audit.Events[0].Details["scope"].ShouldBe("all");

        _bed.Time.Advance(ReportedThreatsCache.Lifetime);
        await List.ExecuteAsync(false, Ct);
        await _reports.Received(2).ListAsync(Arg.Any<MailboxScope>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reading_again_reuses_a_read_from_the_last_thirty_seconds()
    {
        _bed.ActAsGlobal();
        await List.ExecuteAsync(false, Ct);

        await List.ExecuteAsync(true, Ct);
        await _reports.Received(1).ListAsync(Arg.Any<MailboxScope>(), Arg.Any<int>(), Arg.Any<CancellationToken>());

        _bed.Time.Advance(ReportedThreatsCache.MinimumGap);
        await List.ExecuteAsync(true, Ct);
        await _reports.Received(2).ListAsync(Arg.Any<MailboxScope>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Entity_admins_see_only_their_entities_mailboxes_of_the_shared_list()
    {
        _reports.ListAsync(default!, default, Ct).ReturnsForAnyArgs(new ReportedThreats(
            [Report("alice@acme.example", "x@b.example"), Report("bob@other.example", "x@b.example")], ["dan@acme.example", "erin@other.example"], false));
        _bed.ActAsEntityAdmin();

        ReportedThreats mine = (await List.ExecuteAsync(false, Ct)).Value;

        mine.Reports.ShouldHaveSingleItem().Mailbox.ShouldBe("alice@acme.example");
        mine.Unreadable.ShouldBe(["dan@acme.example"]);
        _bed.Audit.Single("phishing.viewed").Details["scope"].ShouldBe("acme.example");
    }

    [Fact]
    public async Task Two_reads_at_once_walk_the_mailboxes_once()
    {
        var gate = new TaskCompletionSource();
        _reports.ListAsync(default!, default, Ct).ReturnsForAnyArgs(async _ =>
        {
            await gate.Task;
            return Result<ReportedThreats>.Success(ReportedThreats.Empty);
        });

        Task<Result<ReportedThreats>> one = Read.RefreshAsync(ReportedThreatsCache.Lifetime, Ct);
        Task<Result<ReportedThreats>> two = Read.RefreshAsync(ReportedThreatsCache.Lifetime, Ct);
        gate.SetResult();
        await Task.WhenAll(one, two);

        await _reports.Received(1).ListAsync(Arg.Any<MailboxScope>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Others_are_refused()
    {
        _bed.ActAsNobody();

        (await List.ExecuteAsync(false, Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task Mail_sent_as_an_own_domain_that_failed_dmarc_is_flagged()
    {
        _bed.ActAsGlobal();

        ReportedThreats list = (await List.ExecuteAsync(false, Ct)).Value;

        list.Impersonations.ShouldHaveSingleItem().FromAddress.ShouldBe("ceo@acme.example");
    }

    [Theory]
    [InlineData("ceo@acme.example", "fail", true)]
    [InlineData("ceo@mail.acme.example", "none", true)]
    [InlineData("ceo@acme.example", null, false)]
    [InlineData("ceo@acme.example", "pass", false)]
    [InlineData("ceo@notacme.example", "fail", false)]
    public void Impersonation_is_an_own_domain_or_subdomain_with_a_recorded_dmarc_result_other_than_pass(string from, string? dmarc, bool impersonates) =>
        ListReportedThreats.Impersonates(Report("a@other.example", from) with { Dmarc = dmarc }, new HashSet<string> { "acme.example" }).ShouldBe(impersonates);

    [Fact]
    public void Senders_reaching_the_most_mailboxes_come_first_with_the_domains_they_were_sent_through()
    {
        var reports = new ReportedThreats(
        [
            Report("alice@acme.example", "x@other.example", 5),
            Report("alice@acme.example", "x@Paypa1.example", 3) with { EnvelopeDomain = "bulk.example" },
            Report("bob@acme.example", "y@paypa1.example", 1) with { EnvelopeDomain = "bulk.example" },
            Report("carol@acme.example", null),
        ], [], false);

        reports.Senders.Select(static s => (s.Domain, s.Reports, s.Mailboxes)).ShouldBe([("paypa1.example", 2, 2), ("other.example", 1, 1)]);
        reports.Senders[0].EnvelopeDomains.ShouldBe(["bulk.example"]);
        reports.Senders[0].Latest.ShouldBe(Monday.AddHours(3));
    }

    [Fact]
    public void A_report_counts_as_missed_only_when_a_filter_recorded_a_verdict_and_none_flagged_it()
    {
        var reports = new ReportedThreats(
        [
            Report("a@acme.example", "x@b.example"),
            Report("a@acme.example", "x@b.example") with { Verdict = new FilterVerdict("legitimate", 0.99, false) },
            Report("a@acme.example", "x@b.example") with { Verdict = new FilterVerdict("legitimate", 0.99, false), SpamFlagged = true },
            Report("a@acme.example", "x@b.example") with { SpamFlagged = false },
            Report("a@acme.example", "x@b.example") with { SpamFlagged = true },
            Report("a@acme.example", "x@b.example") with { Verdict = new FilterVerdict("phishing", 0.97, true), SpamFlagged = false },
        ], [], false);

        reports.MissedByFilter.ShouldBe(2);
        new FilterVerdict("malware", null, true).Dangerous.ShouldBeTrue();
    }

    [Theory]
    [InlineData("a@B.Example", "b.example")]
    [InlineData("no-at-sign", null)]
    [InlineData("trailing@", null)]
    [InlineData(null, null)]
    public void The_sender_domain_is_read_from_the_address(string? address, string? domain) =>
        Report("a@acme.example", address).FromDomain.ShouldBe(domain);

    [Fact]
    public void Scopes_cover_their_domains_and_tell_themselves_apart()
    {
        var scope = new MailboxScope(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "b.example", "a.example" });

        scope.Covers("x@A.example").ShouldBeTrue();
        scope.Covers("x@c.example").ShouldBeFalse();
        scope.Key.ShouldBe("a.example,b.example");
        MailboxScope.All.Covers("anyone@anywhere.example").ShouldBeTrue();
        MailboxScope.All.Key.ShouldBe("*");
    }

    [Fact]
    public void Links_are_shown_inert()
    {
        var link = new ReportedLink("PayPal", "https://paypa1.example/login");

        link.Defanged.ShouldBe("hxxps://paypa1[.]example/login");
        link.Host.ShouldBe("paypa1.example");
        new ReportedLink("", "not a url").Host.ShouldBeNull();
    }

    [Theory]
    [InlineData("mail.acme.example", "acme.example", true)]
    [InlineData("acme.example", "ACME.example", true)]
    [InlineData("notacme.example", "acme.example", false)]
    [InlineData("acme.example", "mail.acme.example", false)]
    public void Domains_contain_their_subdomains_label_wise(string domain, string parent, bool within) =>
        SenderDomains.Within(domain, parent).ShouldBe(within);
}
