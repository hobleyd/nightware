using System.Globalization;

using Microsoft.AspNetCore.Mvc;

using Nightware.Application.Administration;
using Nightware.Application.Administration.Phishing;

namespace Nightware.Admin.Pages.Phishing;

/// <summary>
/// Messages users reported as phishing or malware, across every mailbox (global admins; ADR 0010 D6): the senders
/// reported most first, so a campaign stands out, then each report, newest first. Read live from the mailboxes; a
/// report lives on the message, so one deleted for good leaves the list.
/// </summary>
public sealed class IndexModel(IAdminActor actor, ListReportedThreats list) : ConsolePageModel(actor)
{
    public ReportedThreats Reports { get; private set; } = ReportedThreats.Empty;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!TryGet(await list.ExecuteAsync(cancellationToken), out ReportedThreats reports, out IActionResult? failure))
        {
            return failure!;
        }

        Reports = reports;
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
}
