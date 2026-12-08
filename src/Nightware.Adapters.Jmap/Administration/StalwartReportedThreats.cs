using Microsoft.Extensions.Logging;

using Nightware.Adapters.Jmap.Core;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Adapters.Jmap.Core.Session;
using Nightware.Adapters.Jmap.Mail.Ids;
using Nightware.Adapters.Jmap.Security;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>
/// <see cref="IReportedThreats"/> with the console's credential: in every mailbox, the messages carrying
/// <see cref="JmapThreatReporter.PhishingKeyword"/> or <see cref="JmapThreatReporter.MalwareKeyword"/> (one request per
/// mailbox: the query, the messages and the folder names), a few mailboxes at a time.
/// </summary>
internal sealed partial class StalwartReportedThreats(IStalwartManagementClient management, ILogger<StalwartReportedThreats> logger) : IReportedThreats
{
    /// <summary>How many reported messages are read from one mailbox at most.</summary>
    internal const int PerMailbox = 100;

    /// <summary>How many mailboxes are read at once.</summary>
    internal const int Parallel = 8;

    private static readonly string[] Properties = ["id", "from", "subject", "receivedAt", "keywords", "mailboxIds"];

    public async Task<Result<ReportedThreats>> ListAsync(int limit, CancellationToken cancellationToken)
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

        var reports = new List<ReportedThreat>();
        var unreadable = new List<string>();
        bool truncated = false;
        var gate = new object();
        await System.Threading.Tasks.Parallel.ForEachAsync(
            accounts.Value,
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = cancellationToken },
            async (account, ct) =>
            {
                string address = account.EmailAddress!;
                Result<(IReadOnlyList<ReportedThreat> Reports, bool More)> read =
                    await ReadAsync(ManagedAccount.For(session.Value, account.Id, address), address, ct).ConfigureAwait(false);
                lock (gate)
                {
                    if (read.IsSuccess)
                    {
                        reports.AddRange(read.Value.Reports);
                        truncated |= read.Value.More;
                    }
                    else
                    {
                        LogUnreadable(logger, address, read.Error.Kind);
                        unreadable.Add(address);
                    }
                }
            }).ConfigureAwait(false);

        var newest = reports
            .OrderByDescending(static r => r.ReceivedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static r => r.Mailbox, StringComparer.OrdinalIgnoreCase)
            .ToList();
        truncated |= newest.Count > limit;
        unreadable.Sort(StringComparer.OrdinalIgnoreCase);
        return new ReportedThreats([.. newest.Take(limit)], unreadable, truncated);
    }

    /// <summary>One mailbox's reported messages, newest first, and whether it has more than <see cref="PerMailbox"/>.</summary>
    internal async Task<Result<(IReadOnlyList<ReportedThreat> Reports, bool More)>> ReadAsync(JmapAccount account, string address, CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var query = request.Add(JmapMethods.EmailQuery, new EmailQueryRequest(account.AccountId)
        {
            Filter = EmailFilter.Or(
                new EmailFilter { HasKeyword = JmapThreatReporter.PhishingKeyword },
                new EmailFilter { HasKeyword = JmapThreatReporter.MalwareKeyword }),
            Sort = [new Comparator("receivedAt", IsAscending: false)],
            Limit = PerMailbox + 1,
        });
        var get = request.Add(JmapMethods.EmailGet, new EmailGetRequest(account.AccountId) { Properties = Properties }, query.Ref("ids", JmapPaths.Ids));
        var folders = request.Add(JmapMethods.MailboxGet, new GetRequest(account.AccountId) { Properties = ["id", "name", "role"] });
        Result<JmapResponse> response = await management.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var read = response.Bind(r => r.Get(get).Bind(g => r.Get(folders).Map(f => (Emails: g.List, Folders: f.List))));
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        var names = read.Value.Folders.Where(static m => m.Id is not null)
            .ToDictionary(static m => m.Id!, static m => FolderName(m), StringComparer.Ordinal);
        var reports = read.Value.Emails.Take(PerMailbox).Select(e => Report(address, e, names)).ToList();
        return (reports, read.Value.Emails.Count > PerMailbox);
    }

    internal static ReportedThreat Report(string address, Email email, IReadOnlyDictionary<string, string> folders)
    {
        var keywords = email.Keywords ?? new Dictionary<string, bool>();
        string category = keywords.TryGetValue(JmapThreatReporter.MalwareKeyword, out bool malware) && malware
            ? ReportedThreat.Malware
            : ReportedThreat.Phishing;
        var from = email.From is { Count: > 0 } senders ? senders[0] : null;
        string? folder = email.MailboxIds?.Where(static m => m.Value).Select(m => folders.TryGetValue(m.Key, out string? name) ? name : null).FirstOrDefault(static n => n is not null);
        return new ReportedThreat(address, category, string.IsNullOrWhiteSpace(from?.Name) ? null : from.Name, from?.Email, email.Subject, email.ReceivedAt, folder);
    }

    /// <summary>A folder as users see it: the well-known name for a role (Junk Email, Inbox …), else its own.</summary>
    private static string FolderName(Mailbox mailbox) => mailbox.Role switch
    {
        "junk" => "Junk Email",
        "inbox" => "Inbox",
        "trash" => "Deleted Items",
        "archive" => "Archive",
        _ => mailbox.Name ?? mailbox.Id!,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Phishing reports: {Address}'s mailbox could not be read ({Kind})")]
    private static partial void LogUnreadable(ILogger logger, string address, ErrorKind kind);
}
