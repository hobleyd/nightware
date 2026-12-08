using Nightware.Application.Administration;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class PhishingActionsTests
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private readonly AdminTestBed _bed = new();
    private readonly IReportedThreats _reports = Substitute.For<IReportedThreats>();
    private readonly IBlockedSenders _blocked = Substitute.For<IBlockedSenders>();
    private readonly ReportedThreatsCache _cache;

    public PhishingActionsTests()
    {
        _cache = new ReportedThreatsCache(_bed.Time);
        _bed.Entities.ListAsync(Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<Entity>>.Success([AdminTestBed.AcmeEntity, AdminTestBed.OtherEntity]));
        _blocked.BlockAsync(default!, default).ReturnsForAnyArgs(Result.Success());
        _blocked.UnblockAsync(default!, default).ReturnsForAnyArgs(Result.Success());
    }

    private static CancellationToken Ct => AdminTestBed.Ct;

    private PhishingScope Scope => new(_bed.Actor, _bed.Entities);

    private GetReportedMessage Get => new(_bed.Actor, Scope, _reports, _bed.Audit);

    private RemoveCampaign Remove => new(_bed.Actor, Scope, _reports, _cache, _bed.Audit);

    private BlockSenders Block => new(_bed.Actor, _bed.Entities, _blocked, _bed.Audit);

    private static CampaignCopy Copy(string mailbox, bool movable) =>
        new(mailbox, "e-" + mailbox, "x@paypa1.example", "Pay now", Monday, movable ? "Inbox" : "Junk Email", movable);

    [Fact]
    public async Task A_reported_message_is_shown_and_downloaded_only_in_scope_and_both_are_audited()
    {
        _bed.ActAsEntityAdmin();
        var message = new ReportedMessage(ListReportedThreatsTests.Report("alice@acme.example", "x@b.example"), [], [], "hi");
        _reports.GetAsync("alice@acme.example", "e1", Arg.Any<CancellationToken>()).Returns(message);
        _reports.DownloadAsync("alice@acme.example", "e1", Arg.Any<CancellationToken>()).Returns(new byte[] { 1 });

        (await Get.ExecuteAsync("alice@acme.example", "e1", Ct)).Value.ShouldBe(message);
        (await Get.DownloadAsync("alice@acme.example", "e1", Ct)).Value.ShouldBe(new byte[] { 1 });
        (await Get.ExecuteAsync("bob@other.example", "e1", Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);

        _bed.Audit.Single("phishing.message-viewed").Details["mailbox"].ShouldBe("alice@acme.example");
        _bed.Audit.Single("phishing.message-downloaded").Succeeded.ShouldBeTrue();
        await _reports.DidNotReceive().GetAsync("bob@other.example", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removing_finds_the_copies_again_and_moves_only_the_movable_ones_then_audits()
    {
        _bed.ActAsGlobal();
        var match = new CampaignMatch { InternetMessageId = "m1@paypa1.example" };
        _reports.FindAsync(match, Arg.Any<MailboxScope>(), Arg.Any<CancellationToken>())
            .Returns(new CampaignCopies([Copy("alice@acme.example", true), Copy("bob@acme.example", false)], []));
        _reports.MoveToJunkAsync(default!, Ct).ReturnsForAnyArgs(new CampaignRemoval(1, []));
        _cache.Put(MailboxScope.All, ReportedThreats.Empty with { ReadAt = _bed.Time.GetUtcNow() });

        CampaignRemoval removal = (await Remove.ExecuteAsync(match, Ct)).Value;

        removal.Moved.ShouldBe(1);
        await _reports.Received(1).MoveToJunkAsync(Arg.Is<IReadOnlyList<CampaignCopy>>(c => c.Single().Mailbox == "alice@acme.example"), Arg.Any<CancellationToken>());
        _cache.Get(MailboxScope.All).ShouldBeNull();
        AuditEvent audit = _bed.Audit.Single("phishing.removed");
        audit.Succeeded.ShouldBeTrue();
        audit.Details["moved"].ShouldBe("1");
        audit.Details["mailboxes"].ShouldBe("alice@acme.example");
    }

    [Fact]
    public async Task An_entity_admin_searches_only_their_mailboxes()
    {
        _bed.ActAsEntityAdmin();
        _reports.FindAsync(default!, default!, Ct).ReturnsForAnyArgs(new CampaignCopies([], []));

        await Remove.PreviewAsync(CampaignMatch.Domain("Paypa1.example"), Ct);

        await _reports.Received(1).FindAsync(
            Arg.Is<CampaignMatch>(m => m.FromDomain == "paypa1.example"), Arg.Is<MailboxScope>(s => s.Domains!.Contains("acme.example") && !s.Domains.Contains("other.example")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_match_needs_a_message_id_or_sender_and_subject_or_a_real_domain()
    {
        _bed.ActAsGlobal();

        (await Remove.PreviewAsync(new CampaignMatch { FromAddress = "x@y.example" }, Ct)).Error!.Kind.ShouldBe(ErrorKind.Validation);
        (await Remove.PreviewAsync(CampaignMatch.Domain("not a domain"), Ct)).Error!.Kind.ShouldBe(ErrorKind.Validation);
        RemoveCampaign.Validate(new CampaignMatch { FromAddress = "x@y.example", Subject = "s" }).IsSuccess.ShouldBeTrue();
        CampaignMatch.Copies(ListReportedThreatsTests.Report("a@acme.example", "x@b.example") with { InternetMessageId = "m" })
            .ShouldBe(new CampaignMatch { InternetMessageId = "m", FromAddress = "x@b.example", Subject = "Pay now", Around = Monday });
    }

    [Theory]
    [InlineData("acme.example")]
    [InlineData("mail.acme.example")]
    [InlineData("example")]
    public async Task A_whole_own_domain_or_one_around_it_cannot_be_removed(string domain)
    {
        _bed.ActAsGlobal();

        (await Remove.PreviewAsync(CampaignMatch.Domain(domain), Ct)).Error!.Kind.ShouldBe(ErrorKind.Validation);
        (await Remove.ExecuteAsync(CampaignMatch.Domain(domain), Ct)).IsSuccess.ShouldBeFalse();
        await _reports.DidNotReceiveWithAnyArgs().FindAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task Nothing_movable_moves_nothing()
    {
        _bed.ActAsGlobal();
        _reports.FindAsync(default!, default!, Ct).ReturnsForAnyArgs(new CampaignCopies([Copy("a@acme.example", false)], []));

        (await Remove.ExecuteAsync(CampaignMatch.Domain("x.example"), Ct)).Value.Moved.ShouldBe(0);
        await _reports.DidNotReceiveWithAnyArgs().MoveToJunkAsync(default!, Ct);
    }

    [Fact]
    public async Task Only_global_admins_block_and_never_an_own_domain_or_one_around_it()
    {
        _bed.ActAsEntityAdmin();
        (await Block.BlockAsync("bad.example", Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);

        _bed.ActAsGlobal();
        (await Block.BlockAsync("acme.example", Ct)).Error!.Target.ShouldBe("domain");
        (await Block.BlockAsync("mail.acme.example", Ct)).Error!.Target.ShouldBe("domain");
        (await Block.BlockAsync("example", Ct)).Error!.Kind.ShouldBe(ErrorKind.Validation);
        await _blocked.DidNotReceiveWithAnyArgs().BlockAsync(default!, Ct);

        (await Block.BlockAsync(" Bad.Example ", Ct)).Value.ShouldBe("bad.example");
        await _blocked.Received(1).BlockAsync("bad.example", Arg.Any<CancellationToken>());
        _bed.Audit.Single("phishing.sender-blocked").Details["domain"].ShouldBe("bad.example");

        (await Block.UnblockAsync("bad.example", Ct)).IsSuccess.ShouldBeTrue();
        _bed.Audit.Single("phishing.sender-unblocked").Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task Listing_blocks_is_for_global_admins()
    {
        _blocked.ListAsync(Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<BlockedSender>>.Success([new BlockedSender("bad.example")]));
        _bed.ActAsEntityAdmin();
        (await Block.ListAsync(Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);

        _bed.ActAsGlobal();
        (await Block.ListAsync(Ct)).Value.ShouldBe([new BlockedSender("bad.example")]);
    }

    [Fact]
    public async Task A_failed_block_is_audited_as_failed()
    {
        _bed.ActAsGlobal();
        _blocked.BlockAsync(default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));

        (await Block.BlockAsync("bad.example", Ct)).IsSuccess.ShouldBeFalse();
        _bed.Audit.Single("phishing.sender-blocked").Succeeded.ShouldBeFalse();
    }
}
