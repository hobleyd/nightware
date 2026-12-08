using Microsoft.AspNetCore.Mvc;

using Nightware.Application.Administration;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Pages.Phishing;

/// <summary>
/// One reported message, for an admin to judge without opening it in a mail app: what the filter and DMARC said, every
/// header, where its links really go (shown inert, never clickable), its attachments by name, and its text. The original
/// downloads as an <c>.eml</c> attachment for deeper analysis. Only messages that still carry a report, in a mailbox
/// the admin may see; each view and download is audited.
/// </summary>
public sealed class MessageModel(IAdminActor actor, GetReportedMessage get) : ConsolePageModel(actor)
{
    [BindProperty(SupportsGet = true)]
    public string? Mailbox { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Id { get; set; }

    public ReportedMessage Message { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Mailbox) || string.IsNullOrWhiteSpace(Id))
        {
            return NotFound();
        }

        if (!TryGet(await get.ExecuteAsync(Mailbox, Id, cancellationToken), out ReportedMessage message, out IActionResult? failure))
        {
            return failure!;
        }

        Message = message;
        return Page();
    }

    public async Task<IActionResult> OnGetDownloadAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Mailbox) || string.IsNullOrWhiteSpace(Id))
        {
            return NotFound();
        }

        Result<byte[]> raw = await get.DownloadAsync(Mailbox, Id, cancellationToken);
        if (!raw.IsSuccess)
        {
            return Fail(raw.Error) ?? StatusCode(StatusCodes.Status502BadGateway);
        }

        // An attachment of a type browsers do not render: the original is never shown as a page.
        return File(raw.Value, "message/rfc822", "reported-message.eml");
    }
}
