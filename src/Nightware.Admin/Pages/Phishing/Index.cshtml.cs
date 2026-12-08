using System.Globalization;

using Microsoft.AspNetCore.Mvc;

using Nightware.Application.Administration;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Pages.Phishing;

/// <summary>
/// Messages users reported as phishing or malware (ADR 0010 D6): mail sent as one of your own domains first, then the
/// senders (a campaign stands out by reaching several mailboxes), then each report, newest first, with what the spam
/// filter said on arrival. Global admins see every mailbox and keep the blocked-sender list; entity admins see their
/// entities' mailboxes. The list is read live and kept for two minutes; every look is audited.
/// </summary>
public sealed class IndexModel(IAdminActor actor, ListReportedThreats list, BlockSenders block) : ConsolePageModel(actor)
{
    /// <summary>Reports per page.</summary>
    public const int PageSize = 50;

    public ReportedThreats Reports { get; private set; } = ReportedThreats.Empty;

    public IReadOnlyList<BlockedSender> Blocked { get; private set; } = [];

    /// <summary>The blocked list could not be read (shown, not fatal).</summary>
    public string? BlockedUnread { get; private set; }

    [BindProperty(SupportsGet = true, Name = "p")]
    public int PageNumber { get; set; } = 1;

    [BindProperty(SupportsGet = true)]
    public bool Refresh { get; set; }

    public int Pages => Math.Max(1, (Reports.Reports.Count + PageSize - 1) / PageSize);

    public IEnumerable<ReportedThreat> PageOfReports => Reports.Reports.Skip((Math.Clamp(PageNumber, 1, Pages) - 1) * PageSize).Take(PageSize);

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken) => await RenderAsync(cancellationToken);

    public async Task<IActionResult> OnPostBlockAsync(string? domain, CancellationToken cancellationToken)
    {
        Result<string> blocked = await block.BlockAsync(domain, cancellationToken);
        if (!blocked.IsSuccess)
        {
            return Fail(blocked.Error) ?? await RenderAsync(cancellationToken);
        }

        Notice = $"Mail from {blocked.Value} and its subdomains is now refused when it arrives. Mail already delivered is not touched.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostUnblockAsync(string? domain, CancellationToken cancellationToken)
    {
        Result unblocked = await block.UnblockAsync(domain, cancellationToken);
        if (!unblocked.IsSuccess)
        {
            return Fail(unblocked.Error!) ?? await RenderAsync(cancellationToken);
        }

        Notice = $"Mail from {domain?.Trim().ToLowerInvariant()} is accepted again.";
        return RedirectToPage();
    }

    private async Task<IActionResult> RenderAsync(CancellationToken cancellationToken)
    {
        if (!TryGet(await list.ExecuteAsync(Refresh, cancellationToken), out ReportedThreats reports, out IActionResult? failure))
        {
            return failure!;
        }

        Reports = reports;
        if (Actor.IsGlobal)
        {
            Result<IReadOnlyList<BlockedSender>> blocked = await block.ListAsync(cancellationToken);
            if (blocked.IsSuccess)
            {
                Blocked = blocked.Value;
            }
            else
            {
                BlockedUnread = blocked.Error.Message;
            }
        }

        return Page();
    }

    public static string When(DateTimeOffset? at) =>
        at is { } value ? value.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture) + " UTC" : "—";

    public static string Sender(ReportedThreat report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return (report.FromName, report.FromAddress) switch
        {
            ({ } name, { } address) => $"{name} <{address}>",
            (null, { } address) => address,
            ({ } name, null) => name,
            _ => "(no sender)",
        };
    }

    /// <summary>What the filters said on arrival: the mail server's own, then the AI hook's, each when recorded.</summary>
    public static string Verdict(ReportedThreat report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var said = new List<string>();
        if (report.SpamFlagged is { } flagged)
        {
            said.Add(flagged ? "Mail server: spam" : "Mail server: not spam");
        }

        if (report.Verdict is { } v)
        {
            string p = v.Confidence is { } c ? string.Create(CultureInfo.InvariantCulture, $" {c:0.00}") : string.Empty;
            said.Add($"AI: {v.Category.Replace('_', ' ')}{p}" + (v.Junk ? string.Empty : " (let through)"));
        }

        return said.Count == 0 ? "Not recorded" : string.Join("; ", said);
    }

    public bool Blocks(string domain) => Blocked.Any(b => Application.Administration.Phishing.SenderDomains.Within(domain, b.Domain));
}
