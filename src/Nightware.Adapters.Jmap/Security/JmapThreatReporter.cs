using Nightware.Adapters.Jmap.Mail.Write;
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
/// Phishing and malware reports also set <see cref="ReportMarks"/> in the same update, so they stay apart from ordinary
/// junk: the console lists messages carrying either. Not junk clears both.
/// </summary>
internal sealed class JmapThreatReporter(JmapMailMessageWriter writer, TimeProvider time) : IThreatReporter
{
    public const string PhishingKeyword = ReportMarks.Phishing;

    public const string MalwareKeyword = ReportMarks.Malware;

    public async Task<Result<ThreatSubmission>> ReportAsync(MailboxRef mailbox, MessageId id, ThreatCategory category, CancellationToken cancellationToken)
    {
        var destination = new FolderRef.WellKnown(category == ThreatCategory.NotJunk ? WellKnownFolder.Inbox : WellKnownFolder.JunkEmail);
        var moved = await writer.MoveMarkedAsync(mailbox, id, destination, Marks(category), cancellationToken).ConfigureAwait(false);
        return moved.IsSuccess
            ? new ThreatSubmission(Guid.NewGuid().ToString(), category, moved.Value.Id, time.GetUtcNow())
            {
                InternetMessageId = moved.Value.Email.MessageId is { Count: > 0 } ids ? ids[0] : null,
                Sender = moved.Value.Email.From is { Count: > 0 } from ? from[0].Email : null,
            }
            : moved.Error;
    }

    internal static IReadOnlyDictionary<string, bool> Marks(ThreatCategory category) => category switch
    {
        ThreatCategory.Phishing => new Dictionary<string, bool> { [ReportMarks.Phishing] = true },
        ThreatCategory.Malware => new Dictionary<string, bool> { [ReportMarks.Malware] = true },
        ThreatCategory.NotJunk => ReportMarks.Cleared,
        _ => new Dictionary<string, bool>(),
    };
}
