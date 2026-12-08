using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

using Nightware.Adapters.Jmap.Core;
using Nightware.Adapters.Jmap.Core.Errors;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Adapters.Jmap.Core.Session;
using Nightware.Adapters.Jmap.Mail;
using Nightware.Adapters.Jmap.Mail.Write;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>
/// <see cref="IReportedThreats"/> with the console's credential (ADR 0010 D6). The list is the messages carrying a
/// <see cref="ReportMarks"/> keyword in each mailbox, searched several mailboxes to a request (see <see cref="SearchAsync"/>). From the headers Stalwart wrote on delivery come the envelope
/// sender (<c>Return-Path</c>) and DMARC (the topmost <c>Authentication-Results</c>, which Stalwart prepends); the spam
/// hook's verdict is the last <c>X-Nightware-AI</c>, which Stalwart appends after the message's own, and which the hook
/// makes the only one by deleting any the sender wrote.
/// </summary>
internal sealed partial class StalwartReportedThreats(IStalwartManagementClient management, ILogger<StalwartReportedThreats> logger) : IReportedThreats
{
    /// <summary>How many reported messages are read from one mailbox at most.</summary>
    internal const int PerMailbox = 100;

    /// <summary>How many copies of a campaign are looked for in one mailbox at most.</summary>
    internal const int CopiesPerMailbox = 200;

    /// <summary>How many mailboxes are read at once.</summary>
    internal const int Parallel = 8;

    /// <summary>How much of a reported message's text the details view shows.</summary>
    internal const int MaxText = 20000;

    private static readonly string[] ListProperties = ["id", "from", "subject", "receivedAt", "keywords", "mailboxIds", "messageId", "headers"];

    private static readonly string[] DetailProperties = [.. ListProperties, "blobId", "textBody", "htmlBody", "attachments", "bodyValues"];

    private static readonly string[] CopyProperties = ["id", "from", "subject", "receivedAt", "mailboxIds", "messageId"];

    public async Task<Result<ReportedThreats>> ListAsync(MailboxScope scope, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Result<(JmapSession Session, List<StalwartAccount> Accounts)> visited = await AccountsAsync(scope, cancellationToken).ConfigureAwait(false);
        if (!visited.IsSuccess)
        {
            return visited.Error;
        }

        EmailFilter marked = EmailFilter.Or(new EmailFilter { HasKeyword = ReportMarks.Phishing }, new EmailFilter { HasKeyword = ReportMarks.Malware });
        (List<MailboxHits> hits, List<string> unreadable) = await SearchAsync(visited.Value, marked, PerMailbox + 1, ListProperties, cancellationToken).ConfigureAwait(false);

        bool truncated = hits.Any(static h => h.Emails.Count > PerMailbox);
        var newest = hits
            .SelectMany(h => h.Emails.Take(PerMailbox).Select(e => Report(h.Address, e, FolderNames(h.Folders))))
            .OrderByDescending(static r => r.ReceivedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static r => r.Mailbox, StringComparer.OrdinalIgnoreCase)
            .ToList();
        truncated |= newest.Count > limit;
        return new ReportedThreats([.. newest.Take(limit)], unreadable, truncated);
    }

    /// <summary>One mailbox's matching messages, newest first, with its folders (read only for mailboxes that matched).</summary>
    internal sealed record MailboxHits(string Address, IReadOnlyList<Email> Emails, IReadOnlyList<Mailbox> Folders);

    /// <summary>
    /// Runs one Email/query (+ Email/get) in every mailbox, several mailboxes to an HTTP request: JMAP lets each call name
    /// its own account, so a request carries <c>maxCallsInRequest / 2</c> mailboxes (8 on Stalwart 1.1.0), and
    /// <see cref="Parallel"/> requests run at once. Only the mailboxes that matched are then asked for their folders, in
    /// one more request per batch. A mailbox whose calls fail is reported unreadable; the rest go on.
    /// </summary>
    private async Task<(List<MailboxHits> Hits, List<string> Unreadable)> SearchAsync(
        (JmapSession Session, List<StalwartAccount> Accounts) visited, EmailFilter filter, int limit, IReadOnlyList<string> properties, CancellationToken cancellationToken)
    {
        int perRequest = Math.Max(1, visited.Session.Limits.MaxCallsInRequest / 2);
        var hits = new List<MailboxHits>();
        var unreadable = new List<string>();
        await System.Threading.Tasks.Parallel.ForEachAsync(
            visited.Accounts.Chunk(perRequest),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = cancellationToken },
            async (batch, ct) =>
            {
                (List<MailboxHits> found, List<string> failed) = await SearchBatchAsync(batch, filter, limit, properties, ct).ConfigureAwait(false);
                lock (hits)
                {
                    hits.AddRange(found);
                    unreadable.AddRange(failed);
                }
            }).ConfigureAwait(false);

        foreach (string address in unreadable)
        {
            LogUnreadable(logger, address);
        }

        unreadable.Sort(StringComparer.OrdinalIgnoreCase);
        return (hits, unreadable);
    }

    private async Task<(List<MailboxHits> Found, List<string> Failed)> SearchBatchAsync(
        StalwartAccount[] batch, EmailFilter filter, int limit, IReadOnlyList<string> properties, CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var calls = batch.Select(account =>
        {
            var query = request.Add(JmapMethods.EmailQuery, new EmailQueryRequest(account.Id)
            {
                Filter = filter,
                Sort = [new Comparator("receivedAt", IsAscending: false)],
                Limit = limit,
            });
            return (Account: account, Get: request.Add(JmapMethods.EmailGet, new EmailGetRequest(account.Id) { Properties = properties }, query.Ref("ids", JmapPaths.Ids)));
        }).ToList();
        Result<JmapResponse> response = await management.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return ([], [.. batch.Select(static a => a.EmailAddress!)]);
        }

        var failed = new List<string>();
        var matched = new List<(StalwartAccount Account, IReadOnlyList<Email> Emails)>();
        foreach ((StalwartAccount account, var get) in calls)
        {
            var emails = response.Value.Get(get);
            if (!emails.IsSuccess)
            {
                failed.Add(account.EmailAddress!);
            }
            else if (emails.Value.List.Count > 0)
            {
                matched.Add((account, emails.Value.List));
            }
        }

        if (matched.Count == 0)
        {
            return ([], failed);
        }

        var folderRequest = new JmapRequestBuilder();
        var folderCalls = matched.Select(m => (m.Account, m.Emails, Get: folderRequest.Add(JmapMethods.MailboxGet, new GetRequest(m.Account.Id) { Properties = ["id", "name", "role"] }))).ToList();
        Result<JmapResponse> folderResponse = await management.SendAsync(folderRequest, cancellationToken).ConfigureAwait(false);
        var found = new List<MailboxHits>();
        foreach ((StalwartAccount account, IReadOnlyList<Email> emails, var get) in folderCalls)
        {
            var folders = folderResponse.Bind(r => r.Get(get));
            if (folders.IsSuccess)
            {
                found.Add(new MailboxHits(account.EmailAddress!, emails, folders.Value.List));
            }
            else
            {
                failed.Add(account.EmailAddress!);
            }
        }

        return (found, failed);
    }

    public async Task<Result<ReportedMessage>> GetAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        Result<(JmapAccount Account, Email Email, IReadOnlyList<Mailbox> Folders)> found = await FindReportedAsync(mailbox, id, DetailProperties, cancellationToken).ConfigureAwait(false);
        if (!found.IsSuccess)
        {
            return found.Error;
        }

        (_, Email email, IReadOnlyList<Mailbox> folders) = found.Value;
        ReportedThreat report = Report(mailbox, email, FolderNames(folders));
        string? html = BodyText(email, email.HtmlBody);
        // A message with only an HTML part has it as its text body too: show it as text, never as markup.
        string? plain = email.TextBody?.All(static p => p.Type == "text/html") == true ? null : BodyText(email, email.TextBody);
        string text = plain ?? (html is null ? string.Empty : Tidy(HtmlToText(html)));
        return new ReportedMessage(
            report,
            [.. (email.Headers ?? []).Select(static h => KeyValuePair.Create(h.Name, h.Value.Trim()))],
            Links(html, text),
            text.Length > MaxText ? text[..MaxText] : text)
        {
            Attachments = [.. (email.Attachments ?? []).Select(static a => new ReportedAttachment(a.Name, a.Type, a.Size ?? 0))],
        };
    }

    public async Task<Result<byte[]>> DownloadAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        Result<(JmapAccount Account, Email Email, IReadOnlyList<Mailbox> Folders)> found = await FindReportedAsync(mailbox, id, ["id", "keywords", "blobId"], cancellationToken).ConfigureAwait(false);
        if (!found.IsSuccess)
        {
            return found.Error;
        }

        (JmapAccount account, Email email, _) = found.Value;
        if (email.BlobId is null)
        {
            return Error.NotFound("The message has no stored original.");
        }

        var blobs = new ManagedAccountBlobs(management, account.Session);
        Result<BlobContent> content =
            await blobs.DownloadAsync(account.AccountId, email.BlobId, "message.eml", "message/rfc822", cancellationToken).ConfigureAwait(false);
        if (!content.IsSuccess)
        {
            return content.Error;
        }

        await using Stream stream = await content.Value.Open(cancellationToken).ConfigureAwait(false);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
        return copy.ToArray();
    }

    public async Task<Result<CampaignCopies>> FindAsync(CampaignMatch match, MailboxScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(scope);
        Result<(JmapSession Session, List<StalwartAccount> Accounts)> visited = await AccountsAsync(scope, cancellationToken).ConfigureAwait(false);
        if (!visited.IsSuccess)
        {
            return visited.Error;
        }

        (List<MailboxHits> hits, List<string> unreadable) =
            await SearchAsync(visited.Value, Filter(match, DateTimeOffset.UtcNow), CopiesPerMailbox, CopyProperties, cancellationToken).ConfigureAwait(false);
        return new CampaignCopies(
            [.. hits.SelectMany(h => Copies(h, match))
                .OrderBy(static c => c.Mailbox, StringComparer.OrdinalIgnoreCase).ThenByDescending(static c => c.ReceivedAt)],
            unreadable);
    }

    /// <summary>The real copies among a mailbox's hits, each with whether it may be moved (not from Junk, Deleted Items, Sent or Drafts).</summary>
    private static IEnumerable<CampaignCopy> Copies(MailboxHits hits, CampaignMatch match)
    {
        var names = FolderNames(hits.Folders);
        var stay = hits.Folders.Where(static m => m.Role is MailboxRoles.Junk or MailboxRoles.Trash or MailboxRoles.Sent or MailboxRoles.Drafts)
            .Select(static m => m.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return hits.Emails.Where(e => e.Id is not null && IsCopy(match, e)).Select(e =>
        {
            string[] inFolders = [.. (e.MailboxIds ?? new Dictionary<string, bool>()).Where(static m => m.Value).Select(static m => m.Key)];
            return new CampaignCopy(
                hits.Address, e.Id!, e.From is { Count: > 0 } f ? f[0].Email : null, e.Subject, e.ReceivedAt,
                inFolders.Select(m => names.TryGetValue(m, out string? n) ? n : null).FirstOrDefault(static n => n is not null),
                Movable: inFolders.Length > 0 && !inFolders.Any(stay.Contains));
        });
    }

    public async Task<Result<CampaignRemoval>> MoveToJunkAsync(IReadOnlyList<CampaignCopy> copies, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(copies);
        Result<(JmapSession Session, List<StalwartAccount> Accounts)> visited =
            await AccountsAsync(new MailboxScope(copies.Select(static c => ReportedThreat.DomainOf(c.Mailbox)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)), cancellationToken).ConfigureAwait(false);
        if (!visited.IsSuccess)
        {
            return visited.Error;
        }

        var byMailbox = copies.GroupBy(static c => c.Mailbox, StringComparer.OrdinalIgnoreCase).ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        int moved = 0;
        var failed = new List<string>();
        await EachAsync((visited.Value.Session, [.. visited.Value.Accounts.Where(a => byMailbox.ContainsKey(a.EmailAddress!))]), async (account, address, ct) =>
        {
            Result<int> done = await MoveAsync(account, byMailbox[address], ct).ConfigureAwait(false);
            lock (failed)
            {
                if (done.IsSuccess)
                {
                    moved += done.Value;
                }
                else
                {
                    LogMoveFailed(logger, address, done.Error.Kind);
                    failed.Add(address);
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        failed.Sort(StringComparer.OrdinalIgnoreCase);
        return new CampaignRemoval(moved, failed);
    }

    /// <summary>
    /// The Email/query filter for <paramref name="match"/>: a domain's mail of the last week, or the sender's mail within a
    /// week of the report, which <see cref="IsCopy"/> then narrows to the same Message-ID or the same subject. Stalwart
    /// 1.1.0 does not match <c>Message-ID</c> in a <c>header</c> condition (it matches <c>Subject</c>; verified), so the
    /// Message-ID is compared here; only without a sender is the header condition tried.
    /// </summary>
    internal static EmailFilter Filter(CampaignMatch match, DateTimeOffset now)
    {
        if (match.IsDomain)
        {
            return new EmailFilter { From = match.FromDomain, After = now - CampaignMatch.Window };
        }

        if (string.IsNullOrWhiteSpace(match.FromAddress))
        {
            return new EmailFilter { Header = ["Message-ID", match.InternetMessageId!] };
        }

        DateTimeOffset around = match.Around ?? now;
        return new EmailFilter { From = match.FromAddress, After = around - CampaignMatch.Window, Before = around + CampaignMatch.Window };
    }

    /// <summary>
    /// Whether a message the search found really is a copy: the server's <c>from</c> and <c>subject</c> filters match
    /// text anywhere, so the sender (its domain, label-wise) and the subject are compared exactly here.
    /// </summary>
    internal static bool IsCopy(CampaignMatch match, Email email)
    {
        string? from = email.From is { Count: > 0 } senders ? senders[0].Email : null;
        if (match.IsDomain)
        {
            return ReportedThreat.DomainOf(from) is { } domain && SenderDomains.Within(domain, match.FromDomain!);
        }

        if (!string.IsNullOrWhiteSpace(match.InternetMessageId) && email.MessageId?.Any(m => string.Equals(m, match.InternetMessageId, StringComparison.Ordinal)) == true)
        {
            return true;
        }

        return match.Subject is not null
            && string.Equals(from, match.FromAddress, StringComparison.OrdinalIgnoreCase)
            && string.Equals(email.Subject?.Trim(), match.Subject.Trim(), StringComparison.Ordinal);
    }

    private async Task<Result<int>> MoveAsync(JmapAccount account, List<CampaignCopy> copies, CancellationToken cancellationToken)
    {
        var lookup = new JmapRequestBuilder();
        var folders = lookup.Add(JmapMethods.MailboxGet, new GetRequest(account.AccountId) { Properties = ["id", "role"] });
        Result<IReadOnlyList<Mailbox>> read = (await management.SendAsync(lookup, cancellationToken).ConfigureAwait(false)).Bind(r => r.Get(folders)).Map(static f => f.List);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        string? junk = read.Value.FirstOrDefault(static m => m.Role == MailboxRoles.Junk)?.Id;
        if (junk is null)
        {
            return Error.NotFound("The mailbox has no Junk folder.");
        }

        var request = new JmapRequestBuilder();
        var set = request.Add(JmapMethods.EmailSet, new SetRequest<Email>(account.AccountId)
        {
            Update = copies.ToDictionary(static c => c.Id, c => new Patch().Set("mailboxIds", new JsonObject { [junk] = true }).Build(), StringComparer.Ordinal),
        });
        Result<SetResponse<Email>> done = (await management.SendAsync(request, cancellationToken).ConfigureAwait(false)).Bind(r => r.Get(set));
        if (!done.IsSuccess)
        {
            return done.Error;
        }

        int notUpdated = done.Value.NotUpdated?.Count ?? 0;
        return notUpdated == 0 ? copies.Count : Error.BackendUnavailable($"{notUpdated} of {copies.Count} messages could not be moved.");
    }

    /// <summary>The message <paramref name="id"/> in <paramref name="mailbox"/>, only while it still carries a report mark.</summary>
    private async Task<Result<(JmapAccount Account, Email Email, IReadOnlyList<Mailbox> Folders)>> FindReportedAsync(
        string mailbox, string id, IReadOnlyList<string> properties, CancellationToken cancellationToken)
    {
        Result<JmapSession> session = await management.GetSessionAsync(cancellationToken).ConfigureAwait(false);
        if (!session.IsSuccess)
        {
            return session.Error;
        }

        Result<List<StalwartAccount>> accounts = await StalwartMailboxAccounts.ListAsync(management, cancellationToken).ConfigureAwait(false);
        if (!accounts.IsSuccess)
        {
            return accounts.Error;
        }

        StalwartAccount? owner = accounts.Value.FirstOrDefault(a => string.Equals(a.EmailAddress, mailbox, StringComparison.OrdinalIgnoreCase));
        if (owner is null)
        {
            return Error.NotFound("There is no such mailbox.");
        }

        JmapAccount account = ManagedAccount.For(session.Value, owner.Id, owner.EmailAddress!);
        var request = new JmapRequestBuilder();
        var get = request.Add(JmapMethods.EmailGet, new EmailGetRequest(account.AccountId)
        {
            Ids = [id],
            Properties = properties,
            FetchTextBodyValues = true,
            FetchHtmlBodyValues = true,
            MaxBodyValueBytes = 256 * 1024,
        });
        var folders = request.Add(JmapMethods.MailboxGet, new GetRequest(account.AccountId) { Properties = ["id", "name", "role"] });
        Result<JmapResponse> response = await management.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var read = response.Bind(r => r.Get(get).Bind(g => r.Get(folders).Map(f => (Emails: g.List, Folders: f.List))));
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        Email? email = read.Value.Emails.Count > 0 ? read.Value.Emails[0] : null;
        return email is not null && ReportMarks.AnyIn(email.Keywords)
            ? (account, email, read.Value.Folders)
            : Error.NotFound("That message is not a phishing or malware report (any more).");
    }

    private async Task<Result<(JmapSession Session, List<StalwartAccount> Accounts)>> AccountsAsync(MailboxScope scope, CancellationToken cancellationToken)
    {
        Result<JmapSession> session = await management.GetSessionAsync(cancellationToken).ConfigureAwait(false);
        if (!session.IsSuccess)
        {
            return session.Error;
        }

        Result<List<StalwartAccount>> accounts = await StalwartMailboxAccounts.ListAsync(management, cancellationToken).ConfigureAwait(false);
        return accounts.IsSuccess
            ? (session.Value, [.. accounts.Value.Where(a => scope.Covers(a.EmailAddress!))])
            : accounts.Error;
    }

    private static Task EachAsync(
        (JmapSession Session, List<StalwartAccount> Accounts) visited, Func<JmapAccount, string, CancellationToken, Task> body, CancellationToken cancellationToken) =>
        System.Threading.Tasks.Parallel.ForEachAsync(
            visited.Accounts,
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = cancellationToken },
            (account, ct) => new ValueTask(body(ManagedAccount.For(visited.Session, account.Id, account.EmailAddress!), account.EmailAddress!, ct)));

    internal static ReportedThreat Report(string address, Email email, IReadOnlyDictionary<string, string> folders)
    {
        var keywords = email.Keywords ?? new Dictionary<string, bool>();
        string category = keywords.TryGetValue(ReportMarks.Malware, out bool malware) && malware ? ReportedThreat.Malware : ReportedThreat.Phishing;
        var from = email.From is { Count: > 0 } senders ? senders[0] : null;
        string? folder = email.MailboxIds?.Where(static m => m.Value).Select(m => folders.TryGetValue(m.Key, out string? name) ? name : null).FirstOrDefault(static n => n is not null);
        IReadOnlyList<EmailHeaderValue> headers = email.Headers ?? [];
        return new ReportedThreat(address, email.Id ?? string.Empty, category, string.IsNullOrWhiteSpace(from?.Name) ? null : from.Name, from?.Email, email.Subject, email.ReceivedAt, folder)
        {
            InternetMessageId = email.MessageId is { Count: > 0 } ids ? ids[0] : null,
            EnvelopeDomain = ReportedThreat.DomainOf(ReturnPath(headers)),
            Verdict = Verdict(headers),
            SpamFlagged = SpamFlagged(headers),
            Dmarc = Dmarc(headers),
        };
    }

    /// <summary>The spam hook's verdict: the last <c>X-Nightware-AI</c> (<c>category; p=0.97; junk=yes; dmarc=…</c>).</summary>
    internal static FilterVerdict? Verdict(IReadOnlyList<EmailHeaderValue> headers)
    {
        string? value = headers.LastOrDefault(static h => string.Equals(h.Name, "X-Nightware-AI", StringComparison.OrdinalIgnoreCase))?.Value;
        if (value is null)
        {
            return null;
        }

        string[] parts = [.. value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        if (parts.Length == 0)
        {
            return null;
        }

        double? p = parts.FirstOrDefault(static x => x.StartsWith("p=", StringComparison.Ordinal)) is { } pp
            && double.TryParse(pp[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : null;
        return new FilterVerdict(parts[0].ToLowerInvariant(), p, parts.Any(static x => x.Equals("junk=yes", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The mail server's own verdict: the topmost <c>X-Spam-Status</c> (<c>Yes</c> or <c>No</c>), which Stalwart prepends.</summary>
    internal static bool? SpamFlagged(IReadOnlyList<EmailHeaderValue> headers)
    {
        string? value = headers.FirstOrDefault(static h => string.Equals(h.Name, "X-Spam-Status", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
        return value is null ? null
            : value.StartsWith("Yes", StringComparison.OrdinalIgnoreCase) ? true
            : value.StartsWith("No", StringComparison.OrdinalIgnoreCase) ? false
            : null;
    }

    /// <summary>DMARC from the topmost <c>Authentication-Results</c>: the one Stalwart prepended on delivery.</summary>
    internal static string? Dmarc(IReadOnlyList<EmailHeaderValue> headers)
    {
        string? value = headers.FirstOrDefault(static h => string.Equals(h.Name, "Authentication-Results", StringComparison.OrdinalIgnoreCase))?.Value;
        return value is not null && DmarcPattern().Match(value) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>The envelope sender from the topmost <c>Return-Path</c>; null for a null sender (<c>&lt;&gt;</c>).</summary>
    internal static string? ReturnPath(IReadOnlyList<EmailHeaderValue> headers)
    {
        string? value = headers.FirstOrDefault(static h => string.Equals(h.Name, "Return-Path", StringComparison.OrdinalIgnoreCase))?.Value;
        string? address = value?.Trim().Trim('<', '>').Trim();
        return string.IsNullOrEmpty(address) ? null : address;
    }

    private static Dictionary<string, string> FolderNames(IReadOnlyList<Mailbox> folders) =>
        folders.Where(static m => m.Id is not null).ToDictionary(static m => m.Id!, static m => FolderName(m), StringComparer.Ordinal);

    /// <summary>A folder as users see it: the well-known name for a role (Junk Email, Inbox …), else its own.</summary>
    private static string FolderName(Mailbox mailbox) => mailbox.Role switch
    {
        MailboxRoles.Junk => "Junk Email",
        MailboxRoles.Inbox => "Inbox",
        MailboxRoles.Trash => "Deleted Items",
        MailboxRoles.Sent => "Sent Items",
        MailboxRoles.Drafts => "Drafts",
        MailboxRoles.Archive => "Archive",
        _ => mailbox.Name ?? mailbox.Id!,
    };

    private static string? BodyText(Email email, IReadOnlyList<EmailBodyPart>? parts)
    {
        if (parts is null || email.BodyValues is null)
        {
            return null;
        }

        var values = parts.Select(p => p.PartId is { } id && email.BodyValues.TryGetValue(id, out EmailBodyValue? v) ? v.Value : null).OfType<string>().ToList();
        return values.Count == 0 ? null : string.Join("\n", values);
    }

    /// <summary>Link texts and where they really go: HTML anchors first, then bare URLs in the text.</summary>
    internal static IReadOnlyList<ReportedLink> Links(string? html, string text)
    {
        var links = new List<ReportedLink>();
        if (html is not null)
        {
            foreach (Match anchor in AnchorPattern().Matches(html))
            {
                string href = WebUtility.HtmlDecode(anchor.Groups["href"].Value);
                if (Uri.TryCreate(href, UriKind.Absolute, out Uri? url) && url.Scheme is "http" or "https")
                {
                    links.Add(new ReportedLink(Collapse(HtmlToText(anchor.Groups["text"].Value)), url.AbsoluteUri));
                }
            }
        }

        foreach (Match bare in UrlPattern().Matches(text))
        {
            if (Uri.TryCreate(bare.Value, UriKind.Absolute, out Uri? url) && !links.Any(l => l.Url == url.AbsoluteUri))
            {
                links.Add(new ReportedLink(string.Empty, url.AbsoluteUri));
            }
        }

        return [.. links.DistinctBy(static l => (l.Text, l.Url)).Take(50)];
    }

    internal static string HtmlToText(string html)
    {
        string text = ScriptPattern().Replace(html, " ");
        text = BreakPattern().Replace(text, "\n");
        text = TagPattern().Replace(text, " ");
        return WebUtility.HtmlDecode(text);
    }

    private static string Collapse(string text) => SpacePattern().Replace(text, " ").Trim();

    /// <summary>Text from HTML with its line breaks kept: runs of spaces become one, blank lines at most one.</summary>
    internal static string Tidy(string text) =>
        BlankLinesPattern().Replace(string.Join('\n', text.Split('\n').Select(l => InlineSpacePattern().Replace(l, " ").Trim())), "\n\n").Trim();

    [GeneratedRegex(@"\bdmarc\s*=\s*([a-z]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DmarcPattern();

    [GeneratedRegex("""<a\b[^>]*?href\s*=\s*["'](?<href>[^"']+)["'][^>]*>(?<text>.*?)</a>""", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AnchorPattern();

    [GeneratedRegex(@"https?://[^\s<>""')\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"<(script|style)\b.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ScriptPattern();

    [GeneratedRegex(@"<(br|/p|/div|/tr|/li|/h\d)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BreakPattern();

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"[ \t\u00a0]+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex InlineSpacePattern();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BlankLinesPattern();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Phishing reports: {Address}'s mailbox could not be read")]
    private static partial void LogUnreadable(ILogger logger, string address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Phishing reports: copies in {Address}'s mailbox could not be moved to Junk ({Kind})")]
    private static partial void LogMoveFailed(ILogger logger, string address, ErrorKind kind);
}
