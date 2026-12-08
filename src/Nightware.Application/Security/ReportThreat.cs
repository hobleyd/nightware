using Nightware.Domain.Kernel;
using Nightware.Domain.Security;

namespace Nightware.Application.Security;

/// <summary>
/// Graph <c>POST security/threatSubmission/emailThreats</c> (ADR 0010 D6): reports a message as spam, phishing or
/// malware (filed as junk) or as not junk (back to the Inbox), which trains the mail server's spam classifier.
/// </summary>
public sealed class ReportThreat(IThreatReporter reporter)
{
    public Task<Result<ThreatSubmission>> ExecuteAsync(MailboxRef mailbox, MessageId id, ThreatCategory category, CancellationToken cancellationToken) =>
        Enum.IsDefined(category)
            ? reporter.ReportAsync(mailbox, id, category, cancellationToken)
            : Task.FromResult<Result<ThreatSubmission>>(Error.Validation($"Unknown threat category '{category}'.", "category"));
}
