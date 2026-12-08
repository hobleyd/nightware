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
/// Phishing and malware reports also mark the message <see cref="PhishingKeyword"/> or <see cref="MalwareKeyword"/>
/// in the same update, so they stay apart from ordinary junk: the console lists messages carrying either, and the
/// marks are the only record (ADR 0010 D6). Not junk clears both.
/// </summary>
internal sealed class JmapThreatReporter(JmapMailMessageWriter writer, TimeProvider time) : IThreatReporter
{
    /// <summary>IANA's registered IMAP keyword for phishing (RFC 9051 registry), in JMAP's lower case.</summary>
    public const string PhishingKeyword = "$phishing";

    /// <summary>Nightware's mark for a message reported as malware.</summary>
    public const string MalwareKeyword = "$malware";

    public async Task<Result<ThreatSubmission>> ReportAsync(MailboxRef mailbox, MessageId id, ThreatCategory category, CancellationToken cancellationToken)
    {
        var destination = new FolderRef.WellKnown(category == ThreatCategory.NotJunk ? WellKnownFolder.Inbox : WellKnownFolder.JunkEmail);
        var moved = await writer.MoveAsync(mailbox, id, destination, Marks(category), cancellationToken).ConfigureAwait(false);
        return moved.IsSuccess
            ? new ThreatSubmission(Guid.NewGuid().ToString(), category, moved.Value, time.GetUtcNow())
            : moved.Error;
    }

    internal static IReadOnlyDictionary<string, bool> Marks(ThreatCategory category) => category switch
    {
        ThreatCategory.Phishing => new Dictionary<string, bool> { [PhishingKeyword] = true },
        ThreatCategory.Malware => new Dictionary<string, bool> { [MalwareKeyword] = true },
        ThreatCategory.NotJunk => new Dictionary<string, bool> { [PhishingKeyword] = false, [MalwareKeyword] = false },
        _ => new Dictionary<string, bool>(),
    };
}
