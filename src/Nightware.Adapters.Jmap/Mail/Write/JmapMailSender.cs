using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Nightware.Adapters.Jmap.Core;
using Nightware.Adapters.Jmap.Core.Blobs;
using Nightware.Adapters.Jmap.Core.Errors;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Adapters.Jmap.Core.Session;
using Nightware.Adapters.Jmap.Mail.Ids;
using Nightware.Application.Common.Identity;
using Nightware.Application.Mail;
using Nightware.Domain.Kernel;
using Nightware.Domain.Mail;

namespace Nightware.Adapters.Jmap.Mail.Write;

/// <summary>
/// Sends through JMAP <c>EmailSubmission/set</c>. On success the server itself files the message: moved to
/// Sent Items with <c>$draft</c> cleared (<c>onSuccessUpdateEmail</c>), or destroyed when it is not to be
/// saved (<c>onSuccessDestroyEmail</c>). The envelope is left to the server, which derives it from the
/// headers (Bcc included) and strips Bcc from what it delivers — verified on Stalwart v1.1.
/// <para>
/// Stalwart accepts a submission even when it refuses recipients (see <see cref="SubmissionDelivery"/>),
/// so each submission also reads its <c>deliveryStatus</c>. When every recipient was refused nothing was
/// sent: the message is put back as it was (a draft back in Drafts, a sendMail copy removed) and the
/// refusal returned. When only some were, the send succeeds and a non-delivery report lands in the Inbox.
/// </para>
/// </summary>
internal sealed partial class JmapMailSender(
    IJmapClient jmap,
    IJmapBlobService blobs,
    IJmapMessageLocator locator,
    IUserContext user,
    ILogger<JmapMailSender> logger) : IMailSender
{
    private const string Message = "message";
    private const string Submission = "send";
    private const string NewIdentity = "identity";
    private const string Report = "report";

    private static readonly IReadOnlyList<string> SubmissionProperties = ["id", "undoStatus", "deliveryStatus"];

    private static readonly IReadOnlyList<string> DraftProperties = ["id", "from", "subject", "keywords", "mailboxIds"];

    public async Task<Result> SendDraftAsync(MailboxRef mailbox, MessageId draftId, CancellationToken cancellationToken)
    {
        var located = await jmap.LocateAsync(locator, mailbox, draftId, cancellationToken).ConfigureAwait(false);
        if (!located.IsSuccess)
        {
            return located.Error;
        }

        var (account, jmapId) = (located.Value.Account, located.Value.JmapId);
        var request = new JmapRequestBuilder();
        var draftGet = request.Add(JmapMethods.EmailGet, new EmailGetRequest(account.AccountId) { Ids = [jmapId], Properties = DraftProperties });
        var context = AddContext(request, account.AccountId);
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        var draft = response.Value.Get(draftGet).Bind(WriteSupport.Single);
        if (!draft.IsSuccess)
        {
            return draft.Error;
        }

        if (!ExistingEmail.IsDraft(draft.Value))
        {
            return WriteSupport.NotADraft();
        }

        var read = context.Read(response.Value);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        var from = draft.Value.From is [var sender, ..]
            ? new EmailAddress(sender.Email, sender.Name)
            : SenderIdentity.DefaultFrom(mailbox, user);
        var identity = await IdentityAsync(account, read.Value.Identities, mailbox, from, cancellationToken).ConfigureAwait(false);
        if (!identity.IsSuccess)
        {
            return identity.Error;
        }

        var submit = new JmapRequestBuilder();
        var submission = AddSubmission(submit, account.AccountId, jmapId, identity.Value, read.Value.Mailboxes, saveToSentItems: true);
        var submitted = await jmap.SendAsync(submit, cancellationToken).ConfigureAwait(false);
        var delivery = submitted.Bind(r => Submitted(r, submission));
        if (!delivery.IsSuccess)
        {
            return delivery.Error;
        }

        if (delivery.Value.AllRefused)
        {
            await RestoreDraftAsync(account.AccountId, jmapId, read.Value.Mailboxes, cancellationToken).ConfigureAwait(false);
            return delivery.Value.Refusal();
        }

        await ReportRefusalsAsync(account.AccountId, read.Value.Mailboxes, from, draft.Value.Subject, delivery.Value, cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result> SendAsync(MailboxRef mailbox, DraftContent content, bool saveToSentItems, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var account = await jmap.ResolveAccountAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (!account.IsSuccess)
        {
            return account.Error;
        }

        var accountId = account.Value.AccountId;
        var request = new JmapRequestBuilder();
        var context = AddContext(request, accountId);
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var read = response.Bind(context.Read);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        var from = content.From ?? SenderIdentity.DefaultFrom(mailbox, user);
        var identity = await IdentityAsync(account.Value, read.Value.Identities, mailbox, from, cancellationToken).ConfigureAwait(false);
        if (!identity.IsSuccess)
        {
            return identity.Error;
        }

        // The message is stored before it is submitted (JMAP submits Emails, not MIME). It starts as a
        // draft so that a failed submission leaves nothing in Sent Items.
        var home = WriteMailboxes.IdOfRole(read.Value.Mailboxes, MailboxRoles.Drafts) ?? WriteMailboxes.IdOfRole(read.Value.Mailboxes, MailboxRoles.Sent);
        if (home is null)
        {
            return Error.NotFound("The mailbox has no Drafts or Sent Items folder.");
        }

        var attachments = await DraftAttachments.ForContentAsync(jmap, blobs, locator, account.Value, content, cancellationToken).ConfigureAwait(false);
        if (!attachments.IsSuccess)
        {
            return attachments.Error;
        }

        var outgoing = OutgoingEmail.FromContent(
            content,
            from,
            InternetMessageIds.Mint(mailbox),
            new Dictionary<string, bool>(StringComparer.Ordinal) { [home] = true },
            OutgoingEmail.DraftKeywords,
            attachments.Value);
        if (!outgoing.IsSuccess)
        {
            return outgoing.Error;
        }

        // Create and submit go in one request. Split, a failure after the first HTTP request would
        // leave the created copy in Drafts with nothing to clean it up (the discard below needs both
        // responses).
        var send = new JmapRequestBuilder().RequireSingleRequest();
        var create = send.Add(JmapMethods.EmailSet, new SetRequest<Email>(accountId)
        {
            Create = new Dictionary<string, Email>(StringComparer.Ordinal) { [Message] = outgoing.Value.ToEmail() },
        });
        var submission = AddSubmission(send, accountId, "#" + Message, identity.Value, read.Value.Mailboxes, saveToSentItems);
        var sent = await jmap.SendAsync(send, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            return sent.Error;
        }

        var created = sent.Value.Get(create).Bind(s => s.Created(Message));
        if (!created.IsSuccess)
        {
            return created.Error;
        }

        return await SettleAsync(sent.Value, submission, accountId, created.Value.Id, read.Value.Mailboxes, from, content.Subject, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The MIME, as sent but with a minted Message-ID: imported into Drafts and submitted in one request (JMAP submits
    /// Emails, not MIME), then filed in Sent Items by the server, as <see cref="SendAsync"/> does. The server derives the
    /// envelope from the headers, Bcc included, and strips Bcc from what it delivers.
    /// </summary>
    public async Task<Result> SendMimeAsync(MailboxRef mailbox, ReadOnlyMemory<byte> mime, CancellationToken cancellationToken)
    {
        var prepared = MimeInput.Prepare(mime, mailbox, user);
        if (!prepared.IsSuccess)
        {
            return prepared.Error;
        }

        var account = await jmap.ResolveAccountAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (!account.IsSuccess)
        {
            return account.Error;
        }

        var accountId = account.Value.AccountId;
        var request = new JmapRequestBuilder();
        var context = AddContext(request, accountId);
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var read = response.Bind(context.Read);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        var identity = await IdentityAsync(account.Value, read.Value.Identities, mailbox, prepared.Value.From, cancellationToken).ConfigureAwait(false);
        if (!identity.IsSuccess)
        {
            return identity.Error;
        }

        var home = WriteMailboxes.IdOfRole(read.Value.Mailboxes, MailboxRoles.Drafts) ?? WriteMailboxes.IdOfRole(read.Value.Mailboxes, MailboxRoles.Sent);
        if (home is null)
        {
            return Error.NotFound("The mailbox has no Drafts or Sent Items folder.");
        }

        var blob = await MimeInput.UploadAsync(blobs, accountId, prepared.Value.Message, cancellationToken).ConfigureAwait(false);
        if (!blob.IsSuccess)
        {
            return blob.Error;
        }

        var send = new JmapRequestBuilder().RequireSingleRequest();
        var import = send.Add(JmapMethods.EmailImport, new EmailImportRequest(accountId, new Dictionary<string, EmailImport>(StringComparer.Ordinal)
        {
            [Message] = new(blob.Value, new Dictionary<string, bool>(StringComparer.Ordinal) { [home] = true }) { Keywords = OutgoingEmail.DraftKeywords },
        }));
        var submission = AddSubmission(send, accountId, "#" + Message, identity.Value, read.Value.Mailboxes, saveToSentItems: true);
        var sent = await jmap.SendAsync(send, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            return sent.Error;
        }

        var created = sent.Value.Get(import).Bind(r => r.Created(Message));
        if (!created.IsSuccess)
        {
            return created.Error;
        }

        return await SettleAsync(
            sent.Value, submission, accountId, created.Value.Id, read.Value.Mailboxes, prepared.Value.From, prepared.Value.Message.Subject, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The outcome of a create-and-submit request. A message that was not sent to anyone (submission
    /// refused, or every recipient refused) is removed from the store, so it shows neither in Drafts nor
    /// in Sent Items; the caller still has what it sent.
    /// </summary>
    private async Task<Result> SettleAsync(
        JmapResponse response, SubmissionCalls submission, string accountId, string? storedId, IReadOnlyList<Mailbox> mailboxes,
        EmailAddress from, string? subject, CancellationToken cancellationToken)
    {
        var delivery = Submitted(response, submission);
        if (!delivery.IsSuccess || delivery.Value.AllRefused)
        {
            if (storedId is not null)
            {
                await DiscardAsync(accountId, storedId, cancellationToken).ConfigureAwait(false);
            }

            return delivery.IsSuccess ? delivery.Value.Refusal() : delivery.Error;
        }

        await ReportRefusalsAsync(accountId, mailboxes, from, subject, delivery.Value, cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>The identity sending as <paramref name="from"/>, created for the mailbox's own address when it has none.</summary>
    private async Task<Result<string>> IdentityAsync(JmapAccount account, IReadOnlyList<Identity> identities, MailboxRef mailbox, EmailAddress from, CancellationToken cancellationToken)
    {
        if (SenderIdentity.Find(identities, from.Address)?.Id is { } existing)
        {
            return existing;
        }

        if (!SenderIdentity.MayCreateFor(mailbox, from.Address))
        {
            return SenderIdentity.SendAsDenied(from.Address);
        }

        var request = new JmapRequestBuilder();
        var set = request.Add(JmapMethods.IdentitySet, new SetRequest<Identity>(account.AccountId)
        {
            Create = new Dictionary<string, Identity>(StringComparer.Ordinal)
            {
                [NewIdentity] = new Identity { Name = from.Name ?? string.Empty, Email = from.Address.Trim() },
            },
        });
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var created = response.Bind(r => r.Get(set)).Bind(s => s.Created(NewIdentity));
        return created.Bind<string>(i => i.Id is { } id ? id : JmapErrors.Unexpected("The mail server created an identity without an id."));
    }

    private static SendContext AddContext(JmapRequestBuilder request, string accountId) => new(
        request.Add(JmapMethods.MailboxGet, WriteMailboxes.GetAll(accountId)),
        request.Add(JmapMethods.IdentityGet, new GetRequest(accountId)));

    /// <summary>
    /// The submission, and an <c>EmailSubmission/get</c> of what it created (back-referenced, same request)
    /// for its per-recipient <c>deliveryStatus</c>.
    /// </summary>
    private static SubmissionCalls AddSubmission(
        JmapRequestBuilder request, string accountId, string emailId, string identityId, IReadOnlyList<Mailbox> mailboxes, bool saveToSentItems)
    {
        var onSuccess = $"#{Submission}";
        var set = request.Add(JmapMethods.EmailSubmissionSet, new EmailSubmissionSetRequest(accountId)
        {
            Create = new Dictionary<string, EmailSubmission>(StringComparer.Ordinal)
            {
                [Submission] = new EmailSubmission { IdentityId = identityId, EmailId = emailId },
            },
            OnSuccessUpdateEmail = saveToSentItems
                ? new Dictionary<string, PatchObject>(StringComparer.Ordinal) { [onSuccess] = SentPatch(mailboxes) }
                : null,
            OnSuccessDestroyEmail = saveToSentItems ? null : [onSuccess],
        });
        var status = request.Add(
            JmapMethods.EmailSubmissionGet,
            new GetRequest(accountId) { Properties = SubmissionProperties },
            set.Ref("ids", $"/created/{Submission}/id"));
        return new SubmissionCalls(set, status);
    }

    /// <summary>Files a sent message: into Sent Items (when the mailbox has one), no longer a draft, read.</summary>
    private static PatchObject SentPatch(IReadOnlyList<Mailbox> mailboxes)
    {
        var patch = new Patch()
            .SetEntry("keywords", Keywords.Draft, false)
            .SetEntry("keywords", Keywords.Seen, true);
        if (WriteMailboxes.IdOfRole(mailboxes, MailboxRoles.Sent) is { } sent)
        {
            patch.Set("mailboxIds", new JsonObject { [sent] = true });
        }

        return patch.Build();
    }

    /// <summary>
    /// The submission's outcome: an error when the server refused it, else which recipients it refused.
    /// Once it is accepted the message is on its way, so a failure to file it afterwards, or to read its
    /// delivery status, is logged, not returned: an error would make the user send it again.
    /// </summary>
    private Result<SubmissionDelivery> Submitted(JmapResponse response, SubmissionCalls submission)
    {
        var submitted = response.Get(submission.Set).Bind(s => s.Created(Submission));
        if (!submitted.IsSuccess)
        {
            return submitted.Error;
        }

        var filed = response.GetAdditional(submission.Set, JmapMethods.EmailSet).Then(s => s.AllSucceeded());
        if (!filed.IsSuccess)
        {
            LogNotFiled(logger, filed.Error!.Message);
        }

        var status = response.Get(submission.Status);
        if (!status.IsSuccess)
        {
            LogNoDeliveryStatus(logger, status.Error!.Message);
            return SubmissionDelivery.Accepted;
        }

        return status.Value.List is [var created, ..] ? SubmissionDelivery.Of(created) : SubmissionDelivery.Accepted;
    }

    /// <summary>
    /// Undoes the server's filing of a draft nobody received (<c>onSuccessUpdateEmail</c> ran, since the
    /// submission was created): back in Drafts and a draft again, so it can be corrected and resent.
    /// </summary>
    private async Task RestoreDraftAsync(string accountId, string emailId, IReadOnlyList<Mailbox> mailboxes, CancellationToken cancellationToken)
    {
        var patch = new Patch().SetEntry("keywords", Keywords.Draft, true);
        if (WriteMailboxes.IdOfRole(mailboxes, MailboxRoles.Drafts) is { } drafts)
        {
            patch.Set("mailboxIds", new JsonObject { [drafts] = true });
        }

        var request = new JmapRequestBuilder();
        var set = request.Add(JmapMethods.EmailSet, new SetRequest<Email>(accountId)
        {
            Update = new Dictionary<string, PatchObject>(StringComparer.Ordinal) { [emailId] = patch.Build() },
        });
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var restored = response.Bind(r => r.Get(set)).Then(s => s.Updated(emailId));
        if (!restored.IsSuccess)
        {
            LogNotRestored(logger, restored.Error!.Message);
        }
    }

    /// <summary>Files a non-delivery report for recipients refused when others were not; logged, not returned, if that fails.</summary>
    private async Task ReportRefusalsAsync(
        string accountId, IReadOnlyList<Mailbox> mailboxes, EmailAddress from, string? subject, SubmissionDelivery delivery, CancellationToken cancellationToken)
    {
        if (delivery.Refused.Count == 0)
        {
            return;
        }

        LogPartlyRefused(logger, delivery.Refused.Count, delivery.Recipients);
        if (WriteMailboxes.IdOfRole(mailboxes, MailboxRoles.Inbox) is not { } inbox)
        {
            LogNotReported(logger, "the mailbox has no Inbox");
            return;
        }

        var request = new JmapRequestBuilder();
        var set = request.Add(JmapMethods.EmailSet, new SetRequest<Email>(accountId)
        {
            Create = new Dictionary<string, Email>(StringComparer.Ordinal) { [Report] = delivery.Report(inbox, from, subject) },
        });
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var reported = response.Bind(r => r.Get(set)).Bind(s => s.Created(Report));
        if (!reported.IsSuccess)
        {
            LogNotReported(logger, reported.Error!.Message);
        }
    }

    private async Task DiscardAsync(string accountId, string emailId, CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var set = request.Add(JmapMethods.EmailSet, new SetRequest<Email>(accountId) { Destroy = [emailId] });
        var response = await jmap.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var destroyed = response.Bind(r => r.Get(set)).Then(s => s.Destroyed(emailId));
        // Not found: already gone (onSuccessDestroyEmail ran for a submission whose recipients were all refused).
        if (!destroyed.IsSuccess && destroyed.Error!.Kind != ErrorKind.NotFound)
        {
            LogNotDiscarded(logger, destroyed.Error!.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A message was sent but could not be filed afterwards: {Reason}")]
    private static partial void LogNotFiled(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A message whose submission failed could not be removed from Drafts: {Reason}")]
    private static partial void LogNotDiscarded(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A message was sent but its delivery status could not be read: {Reason}")]
    private static partial void LogNoDeliveryStatus(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A draft no recipient would take could not be put back in Drafts: {Reason}")]
    private static partial void LogNotRestored(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The mail server refused {Refused} of a message's {Recipients} recipients")]
    private static partial void LogPartlyRefused(ILogger logger, int refused, int recipients);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A non-delivery report could not be filed: {Reason}")]
    private static partial void LogNotReported(ILogger logger, string reason);

    /// <summary>An <c>EmailSubmission/set</c> and the <c>EmailSubmission/get</c> reading back its delivery status.</summary>
    private sealed record SubmissionCalls(JmapCall<SetResponse<EmailSubmission>> Set, JmapCall<GetResponse<EmailSubmission>> Status);

    private sealed record SendContext(JmapCall<GetResponse<Mailbox>> Mailboxes, JmapCall<GetResponse<Identity>> Identities)
    {
        public Result<(IReadOnlyList<Mailbox> Mailboxes, IReadOnlyList<Identity> Identities)> Read(JmapResponse response)
        {
            var mailboxes = response.Get(Mailboxes);
            if (!mailboxes.IsSuccess)
            {
                return mailboxes.Error;
            }

            return response.Get(Identities).Map(i => (mailboxes.Value.List, i.List));
        }
    }
}
