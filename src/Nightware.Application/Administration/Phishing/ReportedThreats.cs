using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Phishing;

/// <summary>One message a user reported as phishing or malware, as its mailbox holds it now (ADR 0010 D6).</summary>
/// <param name="Mailbox">The address of the mailbox it is in.</param>
/// <param name="Category"><see cref="ReportedThreat.Phishing"/> or <see cref="ReportedThreat.Malware"/>.</param>
/// <param name="Folder">The folder it is in now (usually Junk); null when the folder could not be named.</param>
public sealed record ReportedThreat(
    string Mailbox, string Category, string? FromName, string? FromAddress, string? Subject, DateTimeOffset? ReceivedAt, string? Folder)
{
    public const string Phishing = "phishing";
    public const string Malware = "malware";

    /// <summary>The sender's domain, lower case; null without a sender address.</summary>
    public string? FromDomain =>
        FromAddress is { } address && address.LastIndexOf('@') is var at and >= 0 && at < address.Length - 1
            ? address[(at + 1)..].ToLowerInvariant()
            : null;
}

/// <summary>Reports from one sender domain: how many and in how many mailboxes (a campaign when more than one).</summary>
public sealed record ReportedSender(string Domain, int Reports, int Mailboxes, DateTimeOffset? Latest);

/// <summary>The reported messages across every mailbox, newest first.</summary>
/// <param name="Unreadable">Mailboxes that could not be read.</param>
/// <param name="Truncated">More reports exist than were listed.</param>
public sealed record ReportedThreats(IReadOnlyList<ReportedThreat> Reports, IReadOnlyList<string> Unreadable, bool Truncated)
{
    public static ReportedThreats Empty { get; } = new([], [], false);

    /// <summary>Reports grouped by sender domain, most reported (then most mailboxes, then newest) first.</summary>
    public IReadOnlyList<ReportedSender> Senders =>
        [.. Reports.Where(static r => r.FromDomain is not null)
            .GroupBy(static r => r.FromDomain!, StringComparer.Ordinal)
            .Select(static g => new ReportedSender(
                g.Key, g.Count(), g.Select(static r => r.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase).Count(), g.Max(static r => r.ReceivedAt)))
            .OrderByDescending(static s => s.Reports).ThenByDescending(static s => s.Mailboxes).ThenByDescending(static s => s.Latest)];
}

/// <summary>
/// Reads, as the console, the messages users reported as phishing or malware. Reports are kept nowhere but on the
/// messages themselves (a mark set with the move into Junk), so a message deleted from Deleted Items leaves the list.
/// </summary>
public interface IReportedThreats
{
    /// <summary>The newest <paramref name="limit"/> reported messages across every mailbox.</summary>
    Task<Result<ReportedThreats>> ListAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>The console's phishing report list (global admins only: it reads every mailbox).</summary>
public sealed class ListReportedThreats(IAdminActor actor, IReportedThreats reports)
{
    /// <summary>How many reports the page lists at most.</summary>
    public const int Limit = 500;

    public async Task<Result<ReportedThreats>> ExecuteAsync(CancellationToken cancellationToken)
    {
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        return allowed.IsSuccess ? await reports.ListAsync(Limit, cancellationToken).ConfigureAwait(false) : allowed.Error;
    }
}
