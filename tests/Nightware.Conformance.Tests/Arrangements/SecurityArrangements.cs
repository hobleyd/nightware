using Nightware.Application.Directory;
using Nightware.Application.Security;
using Nightware.Conformance.Tests.Harness;
using Nightware.Domain.Directory;
using Nightware.Domain.Kernel;
using Nightware.Domain.Security;

namespace Nightware.Conformance.Tests.Arrangements;

/// <summary>
/// Threat submission (ADR 0010 D6, which ended ADR 0001 §43's deferral). The fixture names the mailbox by its directory
/// id, which the directory resolves to the caller. Microsoft answers <c>status: pending</c> while its review runs;
/// Nightware's report is the junk move itself, done before the answer, so it says <c>succeeded</c>.
/// </summary>
public sealed class SecurityArrangements : IConformanceArrangements
{
    private const string UserId = "4a7c1f9e-2b3d-4e5f-8a9b-0c1d2e3f4a5b";
    private const string MessageId = "AAMkAGVmMDEzMTM4LTZmYWUtNDdkNC1hMDZiLTU1OGY5OTZhYmY4OABGAAAAAAAiQ8W967B7TKBjgx9rVEURBwAiIsqMbYjsT5e-T7KzowPTAAAAAAEMAAAiIsqMbYjsT5e-T7KzowPTAAAYbvZDAAA=";

    public IEnumerable<ConformanceArrangement> Arrangements()
    {
        yield return new ConformanceArrangement("security.threat-submission.email-threats.create", static fakes =>
        {
            fakes.For<IUserDirectory>().GetAsync(UserId, Arg.Any<CancellationToken>())
                .Returns(new DirectoryUser(UserId, "Me", ConformanceHost.UserEmail) { Mail = ConformanceHost.UserEmail });
            fakes.For<IThreatReporter>()
                .ReportAsync(new MailboxRef(ConformanceHost.UserEmail), new MessageId(MessageId), ThreatCategory.Phishing, Arg.Any<CancellationToken>())
                .Returns(new ThreatSubmission(
                    "49c5ef5b-1f65-444a-e6b9-08d772ea2059",
                    ThreatCategory.Phishing,
                    new MessageId(MessageId),
                    new DateTimeOffset(2026, 6, 1, 10, 10, 0, TimeSpan.Zero)));
        })
        {
            IgnorePaths = ["status"],
        };
    }
}
