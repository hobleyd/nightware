using Microsoft.AspNetCore.Mvc;

using Nightware.Application.Administration;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Pages.Phishing;

/// <summary>
/// Removing a campaign: the copies of one reported message (same Message-ID, or same sender and subject within a week
/// of it), or a sender domain's mail of the last week, in every mailbox the admin may act on. The page lists what it
/// found; removing moves those still in an Inbox or other folder into Junk, found again at that moment. Nothing is
/// deleted, and the copies are not counted as reports.
/// </summary>
public sealed class RemoveModel(IAdminActor actor, GetReportedMessage reported, RemoveCampaign remove) : ConsolePageModel(actor)
{
    [BindProperty(SupportsGet = true)]
    public string? Mailbox { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Id { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Domain { get; set; }

    /// <summary>The report the copies are of (null for a domain).</summary>
    public ReportedThreat? Report { get; private set; }

    public CampaignCopies Copies { get; private set; } = new([], []);

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Result<CampaignMatch> match = await MatchAsync(cancellationToken);
        if (!match.IsSuccess)
        {
            return Fail(match.Error) ?? Page();
        }

        if (!TryGet(await remove.PreviewAsync(match.Value, cancellationToken), out CampaignCopies copies, out IActionResult? failure))
        {
            return failure!;
        }

        Copies = copies;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(bool confirm, CancellationToken cancellationToken)
    {
        if (!confirm)
        {
            ModelState.AddModelError(string.Empty, "Tick the box to confirm moving the copies to Junk.");
            return await OnGetAsync(cancellationToken);
        }

        Result<CampaignMatch> match = await MatchAsync(cancellationToken);
        if (!match.IsSuccess)
        {
            return Fail(match.Error) ?? Page();
        }

        Result<CampaignRemoval> removed = await remove.ExecuteAsync(match.Value, cancellationToken);
        if (!removed.IsSuccess)
        {
            return Fail(removed.Error) ?? await OnGetAsync(cancellationToken);
        }

        Notice = RemovedNotice(removed.Value);
        return RedirectToPage("/Phishing/Index");
    }

    internal static string RemovedNotice(CampaignRemoval removal)
    {
        ArgumentNullException.ThrowIfNull(removal);
        string moved = removal.Moved == 1 ? "1 message was moved to Junk." : $"{removal.Moved} messages were moved to Junk.";
        return removal.Failed.Count == 0 ? moved : $"{moved} These mailboxes could not be changed; try again: {string.Join(", ", removal.Failed)}";
    }

    /// <summary>The domain asked for, or the copies of the report named by mailbox and id (read, and so audited, here).</summary>
    private async Task<Result<CampaignMatch>> MatchAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(Domain))
        {
            return CampaignMatch.Domain(Domain);
        }

        if (string.IsNullOrWhiteSpace(Mailbox) || string.IsNullOrWhiteSpace(Id))
        {
            return Error.Validation("Name a reported message or a sender domain.", "message");
        }

        Result<ReportedMessage> message = await reported.ExecuteAsync(Mailbox, Id, cancellationToken);
        if (!message.IsSuccess)
        {
            return message.Error;
        }

        Report = message.Value.Report;
        return CampaignMatch.Copies(message.Value.Report);
    }
}
