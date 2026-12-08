using Nightware.Application.Security;
using Nightware.Domain.Kernel;
using Nightware.Domain.Security;

namespace Nightware.Application.Tests.Security;

public sealed class ReportThreatTests
{
    private static readonly MailboxRef Me = new("me@example.com");
    private static readonly MessageId Message = new("m-1");

    private readonly IThreatReporter _reporter = Substitute.For<IThreatReporter>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Passes_the_report_to_the_reporter()
    {
        var submission = new ThreatSubmission("s", ThreatCategory.Phishing, Message, DateTimeOffset.UnixEpoch);
        _reporter.ReportAsync(Me, Message, ThreatCategory.Phishing, Arg.Any<CancellationToken>()).Returns(submission);

        var result = await new ReportThreat(_reporter).ExecuteAsync(Me, Message, ThreatCategory.Phishing, Ct);

        result.Value.ShouldBeSameAs(submission);
    }

    [Fact]
    public async Task An_undefined_category_is_a_validation_error_and_reports_nothing()
    {
        var result = await new ReportThreat(_reporter).ExecuteAsync(Me, Message, (ThreatCategory)42, Ct);

        result.Error!.Kind.ShouldBe(ErrorKind.Validation);
        await _reporter.DidNotReceiveWithAnyArgs().ReportAsync(default, default, default, Arg.Any<CancellationToken>());
    }
}
