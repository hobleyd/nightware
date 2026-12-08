using Nightware.Application.Mail;
using Nightware.Application.Security;
using Nightware.Domain.Kernel;
using Nightware.Domain.Mail;
using Nightware.Domain.Security;

namespace Nightware.Adapters.Jmap.Security;

/// <summary>
/// <see cref="IThreatReporter"/> over the caller's own JMAP session (ADR 0010 D6): a report is the same move Graph's
/// <c>POST messages/{id}/move</c> makes, into Junk for spam, phishing and malware and back to the Inbox for not junk.
/// Stalwart turns a move into or out of Junk into a spam or ham training sample for its classifier, so the move is the
/// training. A message already in the target folder stays there.
/// </summary>
internal sealed class JmapThreatReporter(IMailMessageWriter writer, TimeProvider time) : IThreatReporter
{
    public async Task<Result<ThreatSubmission>> ReportAsync(MailboxRef mailbox, MessageId id, ThreatCategory category, CancellationToken cancellationToken)
    {
        var destination = new FolderRef.WellKnown(category == ThreatCategory.NotJunk ? WellKnownFolder.Inbox : WellKnownFolder.JunkEmail);
        var moved = await writer.MoveAsync(mailbox, id, destination, cancellationToken).ConfigureAwait(false);
        return moved.IsSuccess
            ? new ThreatSubmission(Guid.NewGuid().ToString(), category, moved.Value, time.GetUtcNow())
            : moved.Error;
    }
}
