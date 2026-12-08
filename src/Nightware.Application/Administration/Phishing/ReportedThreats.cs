using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Phishing;

/// <summary>What Nightware's spam hook said about a message on arrival (its <c>X-Nightware-AI</c> header).</summary>
/// <param name="Category">One of the AI categories (<c>phishing</c>, <c>legitimate</c> …).</param>
/// <param name="Junk">Whether the hook filed it as junk.</param>
public sealed record FilterVerdict(string Category, double? Confidence, bool Junk)
{
    /// <summary>The hook judged it phishing or malware.</summary>
    public bool Dangerous => Category is ReportedThreat.Phishing or ReportedThreat.Malware;
}

/// <summary>One message a user reported as phishing or malware, as its mailbox holds it now (ADR 0010 D6).</summary>
/// <param name="Mailbox">The address of the mailbox it is in.</param>
/// <param name="Id">The message's id in that mailbox (the mail server's), for the actions on it.</param>
/// <param name="Category"><see cref="Phishing"/> or <see cref="Malware"/>.</param>
/// <param name="Folder">The folder it is in now (usually Junk); null when the folder could not be named.</param>
public sealed record ReportedThreat(
    string Mailbox, string Id, string Category, string? FromName, string? FromAddress, string? Subject, DateTimeOffset? ReceivedAt, string? Folder)
{
    public const string Phishing = "phishing";
    public const string Malware = "malware";

    /// <summary>The <c>Message-ID</c> header, without angle brackets.</summary>
    public string? InternetMessageId { get; init; }

    /// <summary>The envelope sender's domain (<c>Return-Path</c>): what a sender block applies to.</summary>
    public string? EnvelopeDomain { get; init; }

    /// <summary>The AI spam hook's verdict on arrival; null when the hook did not classify it (AI off, native mode, or skipped).</summary>
    public FilterVerdict? Verdict { get; init; }

    /// <summary>The mail server's own spam filter on arrival (its <c>X-Spam-Status</c>); null when not recorded.</summary>
    public bool? SpamFlagged { get; init; }

    /// <summary>DMARC as the mail server found it on arrival (<c>pass</c>, <c>fail</c>, <c>none</c> …); null when not recorded.</summary>
    public string? Dmarc { get; init; }

    /// <summary>The From domain is one of the deployment's own and DMARC was recorded as not passing: someone is sending as you.</summary>
    public bool ImpersonatesOwnDomain { get; init; }

    /// <summary>The sender's domain, lower case; null without a sender address.</summary>
    public string? FromDomain => DomainOf(FromAddress);

    /// <summary>The mailbox's own domain, lower case.</summary>
    public string? MailboxDomain => DomainOf(Mailbox);

    /// <summary>
    /// The filters recorded a verdict and neither sent it to Junk: the mail server's own did not flag it and the AI hook,
    /// if it ran, did not file it. A message with no recorded verdict at all is not counted either way.
    /// </summary>
    public bool MissedByFilter => (SpamFlagged is not null || Verdict is not null) && SpamFlagged != true && Verdict?.Junk != true;

    public static string? DomainOf(string? address) =>
        address is not null && address.LastIndexOf('@') is var at and >= 0 && at < address.Length - 1
            ? address[(at + 1)..].ToLowerInvariant()
            : null;
}

/// <summary>Reports from one sender domain: how many and in how many mailboxes (a campaign when more than one).</summary>
public sealed record ReportedSender(string Domain, int Reports, int Mailboxes, DateTimeOffset? Latest)
{
    /// <summary>Envelope sender domains seen with this From domain: what blocking it would refuse.</summary>
    public IReadOnlyList<string> EnvelopeDomains { get; init; } = [];
}

/// <summary>The reported messages across the mailboxes read, newest first.</summary>
/// <param name="Unreadable">Mailboxes that could not be read.</param>
/// <param name="Truncated">More reports exist than were listed.</param>
public sealed record ReportedThreats(IReadOnlyList<ReportedThreat> Reports, IReadOnlyList<string> Unreadable, bool Truncated)
{
    public static ReportedThreats Empty { get; } = new([], [], false);

    /// <summary>When the mailboxes were read (the list is kept for a short while; see <see cref="ListReportedThreats"/>).</summary>
    public DateTimeOffset? ReadAt { get; init; }

    /// <summary>Reports grouped by sender domain, most mailboxes (then most reports, then newest) first.</summary>
    public IReadOnlyList<ReportedSender> Senders =>
        [.. Reports.Where(static r => r.FromDomain is not null)
            .GroupBy(static r => r.FromDomain!, StringComparer.Ordinal)
            .Select(static g => new ReportedSender(
                g.Key, g.Count(), g.Select(static r => r.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase).Count(), g.Max(static r => r.ReceivedAt))
            {
                EnvelopeDomains = [.. g.Select(static r => r.EnvelopeDomain).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            })
            .OrderByDescending(static s => s.Mailboxes).ThenByDescending(static s => s.Reports).ThenByDescending(static s => s.Latest)];

    /// <summary>Reports of mail sent as one of the deployment's own domains, newest first.</summary>
    public IReadOnlyList<ReportedThreat> Impersonations => [.. Reports.Where(static r => r.ImpersonatesOwnDomain)];

    /// <summary>Reports the spam filter let through: what to tune it on.</summary>
    public int MissedByFilter => Reports.Count(static r => r.MissedByFilter);
}

/// <summary>Which mailboxes an operation may touch: every one (null) or those on the given domains.</summary>
public sealed record MailboxScope(IReadOnlySet<string>? Domains)
{
    public static MailboxScope All { get; } = new((IReadOnlySet<string>?)null);

    public bool IsAll => Domains is null;

    public bool Covers(string mailbox) =>
        Domains is null || (ReportedThreat.DomainOf(mailbox) is { } domain && Domains.Contains(domain));

    /// <summary>A key that tells scopes apart, for caching.</summary>
    public string Key => Domains is null ? "*" : string.Join(',', Domains.Order(StringComparer.Ordinal));
}

/// <summary>
/// How to find other copies of a reported message: the same <c>Message-ID</c>, or the same sender address and subject
/// within <see cref="Window"/> of <see cref="Around"/>; or, for a whole campaign, any mail from <see cref="FromDomain"/>
/// (and its subdomains) in the <see cref="Window"/> before now.
/// </summary>
public sealed record CampaignMatch
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public string? InternetMessageId { get; init; }

    public string? FromAddress { get; init; }

    public string? Subject { get; init; }

    public DateTimeOffset? Around { get; init; }

    public string? FromDomain { get; init; }

    public bool IsDomain => FromDomain is not null;

    public static CampaignMatch Copies(ReportedThreat report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return new() { InternetMessageId = report.InternetMessageId, FromAddress = report.FromAddress, Subject = report.Subject, Around = report.ReceivedAt };
    }

    public static CampaignMatch Domain(string domain) => new() { FromDomain = domain.Trim().ToLowerInvariant() };
}

/// <summary>One copy found in a mailbox: what removing it would move.</summary>
/// <param name="Folder">The folder it is in now.</param>
/// <param name="Movable">False when it is already in Junk or Deleted Items, or is the mailbox's own sent mail or draft.</param>
public sealed record CampaignCopy(string Mailbox, string Id, string? FromAddress, string? Subject, DateTimeOffset? ReceivedAt, string? Folder, bool Movable);

/// <summary>The copies found, and the mailboxes that could not be searched.</summary>
public sealed record CampaignCopies(IReadOnlyList<CampaignCopy> Copies, IReadOnlyList<string> Unreadable)
{
    public int Movable => Copies.Count(static c => c.Movable);

    public int Mailboxes => Copies.Where(static c => c.Movable).Select(static c => c.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase).Count();
}

/// <summary>What a removal did.</summary>
public sealed record CampaignRemoval(int Moved, IReadOnlyList<string> Failed);

/// <summary>A reported message for an admin to judge without opening it in a mail app: headers, links made inert, text.</summary>
public sealed record ReportedMessage(ReportedThreat Report, IReadOnlyList<KeyValuePair<string, string>> Headers, IReadOnlyList<ReportedLink> Links, string Text)
{
    public IReadOnlyList<ReportedAttachment> Attachments { get; init; } = [];
}

/// <summary>A link as shown (its text) and where it really goes, never clickable.</summary>
public sealed record ReportedLink(string Text, string Url)
{
    /// <summary>The URL made inert for display: <c>hxxps://host[.]example/…</c>.</summary>
    public string Defanged =>
        Url.Replace("http://", "hxxp://", StringComparison.OrdinalIgnoreCase).Replace("https://", "hxxps://", StringComparison.OrdinalIgnoreCase).Replace(".", "[.]", StringComparison.Ordinal);

    public string? Host => Uri.TryCreate(Url, UriKind.Absolute, out Uri? uri) ? uri.Host : null;
}

public sealed record ReportedAttachment(string? Name, string? Type, long Size);

/// <summary>
/// Reads and acts, as the console, on messages users reported as phishing or malware. Reports are kept nowhere but on
/// the messages themselves (a mark set with the move into Junk), so a message deleted for good leaves the list.
/// </summary>
public interface IReportedThreats
{
    /// <summary>The newest <paramref name="limit"/> reported messages in the mailboxes <paramref name="scope"/> covers.</summary>
    Task<Result<ReportedThreats>> ListAsync(MailboxScope scope, int limit, CancellationToken cancellationToken);

    /// <summary>One reported message in full; NotFound when it is gone or no longer carries a report mark.</summary>
    Task<Result<ReportedMessage>> GetAsync(string mailbox, string id, CancellationToken cancellationToken);

    /// <summary>The reported message as received (RFC 5322); NotFound as for <see cref="GetAsync"/>.</summary>
    Task<Result<byte[]>> DownloadAsync(string mailbox, string id, CancellationToken cancellationToken);

    /// <summary>The copies <paramref name="match"/> finds in the mailboxes <paramref name="scope"/> covers.</summary>
    Task<Result<CampaignCopies>> FindAsync(CampaignMatch match, MailboxScope scope, CancellationToken cancellationToken);

    /// <summary>Moves <paramref name="copies"/> into each mailbox's Junk; never deletes, never marks them as reports.</summary>
    Task<Result<CampaignRemoval>> MoveToJunkAsync(IReadOnlyList<CampaignCopy> copies, CancellationToken cancellationToken);
}

/// <summary>A sender domain refused at SMTP (the mail server's <c>spam-block</c> list), with its subdomains.</summary>
public sealed record BlockedSender(string Domain);

/// <summary>The mail server's list of refused sender domains (the envelope sender's, as SMTP sees it).</summary>
public interface IBlockedSenders
{
    Task<Result<IReadOnlyList<BlockedSender>>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Refuses mail whose envelope sender is <paramref name="domain"/> or a subdomain of it.</summary>
    Task<Result> BlockAsync(string domain, CancellationToken cancellationToken);

    Task<Result> UnblockAsync(string domain, CancellationToken cancellationToken);
}

/// <summary>The console's phishing settings (<c>Phishing</c> section).</summary>
public sealed class PhishingOptions
{
    public const string SectionName = "Phishing";

    /// <summary>How often the console reads every mailbox's reports in the background; zero turns it off (pages read when they need to).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(5);
}
