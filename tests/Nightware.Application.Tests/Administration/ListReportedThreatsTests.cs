using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class ListReportedThreatsTests
{
    private static readonly DateTimeOffset Monday = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private readonly AdminTestBed _bed = new();
    private readonly IReportedThreats _reports = Substitute.For<IReportedThreats>();

    private static CancellationToken Ct => AdminTestBed.Ct;

    private ListReportedThreats List => new(_bed.Actor, _reports);

    private static ReportedThreat Report(string mailbox, string? from, int hour = 0) =>
        new(mailbox, ReportedThreat.Phishing, null, from, "Pay now", Monday.AddHours(hour), "Junk Email");

    [Fact]
    public async Task Global_admins_get_the_newest_reports_across_every_mailbox()
    {
        _bed.ActAsGlobal();
        _reports.ListAsync(ListReportedThreats.Limit, Ct).Returns(ReportedThreats.Empty);

        (await List.ExecuteAsync(Ct)).Value.ShouldBe(ReportedThreats.Empty);
    }

    [Fact]
    public async Task Entity_admins_may_not_read_every_mailbox()
    {
        _bed.ActAsEntityAdmin();

        (await List.ExecuteAsync(Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
        await _reports.DidNotReceiveWithAnyArgs().ListAsync(default, Ct);
    }

    [Fact]
    public void Senders_reaching_the_most_mailboxes_come_first()
    {
        var reports = new ReportedThreats(
        [
            Report("alice@acme.example", "x@Paypa1.example", 3),
            Report("bob@acme.example", "y@paypa1.example", 1),
            Report("alice@acme.example", "z@other.example", 5),
            Report("carol@acme.example", null),
        ], [], false);

        reports.Senders.ShouldBe(
        [
            new ReportedSender("paypa1.example", 2, 2, Monday.AddHours(3)),
            new ReportedSender("other.example", 1, 1, Monday.AddHours(5)),
        ]);
    }

    [Theory]
    [InlineData("a@B.Example", "b.example")]
    [InlineData("no-at-sign", null)]
    [InlineData("trailing@", null)]
    [InlineData(null, null)]
    public void The_sender_domain_is_read_from_the_address(string? address, string? domain) =>
        Report("a@acme.example", address).FromDomain.ShouldBe(domain);
}
