using System.Globalization;
using System.Text;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Domain.Kernel;
using Nightware.Domain.Mail;

namespace Nightware.Adapters.Jmap.Mail.Write;

/// <summary>A recipient the server refused while the message was being submitted, with its SMTP reply.</summary>
internal sealed record RefusedRecipient(string Address, string Reply);

/// <summary>
/// What became of each recipient of a submission the server accepted. Stalwart checks every recipient
/// as it submits (as an SMTP server would at <c>RCPT TO</c>) and still creates the EmailSubmission when
/// some, or all, are refused: those carry <c>delivered: "no"</c> and the server's reply in
/// <c>deliveryStatus</c>. Nothing is queued for them, so no bounce (DSN) is ever written; the client is
/// expected to read the status. Without that, a message to a local domain's missing mailbox is reported
/// sent and silently goes nowhere.
/// </summary>
internal sealed record SubmissionDelivery(IReadOnlyList<RefusedRecipient> Refused, int Recipients)
{
    /// <summary>Delivered (or queued) to every recipient as far as the server can tell.</summary>
    public static readonly SubmissionDelivery Accepted = new([], 0);

    /// <summary>Every recipient was refused: nothing was sent.</summary>
    public bool AllRefused => Recipients > 0 && Refused.Count == Recipients;

    /// <summary>The refusals in <paramref name="submission"/>'s <c>deliveryStatus</c>; none when it has no status.</summary>
    public static SubmissionDelivery Of(EmailSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (submission.DeliveryStatus is not { Count: > 0 } status)
        {
            return Accepted;
        }

        var refused = status
            .Where(s => string.Equals(s.Value?.Delivered, "no", StringComparison.Ordinal))
            .OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
            .Select(s => new RefusedRecipient(s.Key, Reply(s.Value.SmtpReply)))
            .ToList();
        return new SubmissionDelivery(refused, status.Count);
    }

    /// <summary>The error for a message no recipient would take, naming each recipient and the server's reply.</summary>
    public Error Refusal() => new(
        ErrorKind.Validation,
        "ErrorInvalidRecipients",
        "The message was not sent. The mail server refused " + string.Join("; ", Refused.Select(r => $"{r.Address} ({r.Reply})")) + ".");

    /// <summary>
    /// A non-delivery report for the recipients that were refused when others were not, filed unread in
    /// <paramref name="inboxId"/> as Exchange would: the message went, but not to everyone. The server dates it.
    /// </summary>
    public Email Report(string inboxId, EmailAddress sender, string? subject)
    {
        ArgumentNullException.ThrowIfNull(sender);
        var body = new StringBuilder()
            .AppendLine("Your message couldn't be delivered to these recipients:")
            .AppendLine();
        foreach (var refused in Refused)
        {
            body.Append("  ").AppendLine(refused.Address)
                .Append("    ").AppendLine(refused.Reply)
                .AppendLine();
        }

        body.AppendLine(string.IsNullOrWhiteSpace(subject)
            ? "It was sent to everyone else."
            : string.Create(CultureInfo.InvariantCulture, $"\"{subject}\" was sent to everyone else."));

        return new Email
        {
            MailboxIds = new Dictionary<string, bool>(StringComparer.Ordinal) { [inboxId] = true },
            Keywords = new Dictionary<string, bool>(StringComparer.Ordinal),
            From = [new EmailAddressValue("Mail Delivery System", "MAILER-DAEMON@" + Domain(sender.Address))],
            To = [new EmailAddressValue(sender.Name, sender.Address.Trim())],
            Subject = "Undeliverable: " + (string.IsNullOrWhiteSpace(subject) ? "(no subject)" : subject),
            BodyValues = new Dictionary<string, EmailBodyValue>(StringComparer.Ordinal) { ["text"] = new(body.ToString()) },
            TextBody = [new EmailBodyPart { PartId = "text", Type = "text/plain" }],
        };
    }

    private static string Reply(string? reply) => string.IsNullOrWhiteSpace(reply) ? "refused" : reply.Trim();

    private static string Domain(string address)
    {
        var at = address.LastIndexOf('@');
        return at >= 0 && at < address.Length - 1 ? address[(at + 1)..].Trim() : "localhost";
    }
}
