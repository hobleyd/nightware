using System.Globalization;

using Microsoft.AspNetCore.Mvc;

using Nightware.Application.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Pages.Ai;

/// <summary>
/// The AI service the stack uses (ADR 0010), global admins only: Stalwart's spam classification (its own AI stage when
/// licensed, Nightware's hook otherwise) and Nextcloud's recording transcripts and summaries. Read from both backends on
/// every visit; keys are entered, never shown.
/// </summary>
public sealed class IndexModel(IAdminActor actor, GetAiSettings getSettings, ApplyAiSettings applySettings) : ConsolePageModel(actor)
{
    public AiOverview Overview { get; private set; } = null!;

    /// <summary>The form's non-secret fields, kept across a failed post.</summary>
    [BindProperty]
    public AiForm Form { get; set; } = new();

    public IReadOnlyList<AiProviderKind> Kinds => AiProviderKinds.All;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        IActionResult? failure = await LoadAsync(cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        Form = AiForm.From(Overview);
        return Page();
    }

    /// <summary>Keys are handler arguments, never bound properties, so a failed post cannot render them back.</summary>
    public async Task<IActionResult> OnPostApplyAsync(string? apiKey, string? transcriptionApiKey, CancellationToken cancellationToken)
    {
        if (!AiProviderKinds.TryParse(Form.Kind, out AiProviderKind kind))
        {
            ModelState.AddModelError(string.Empty, "Choose the kind of AI service from the list.");
            return await RenderAsync(cancellationToken);
        }

        double? reject = null;
        if (!string.IsNullOrWhiteSpace(Form.RejectAbove))
        {
            if (!double.TryParse(Form.RejectAbove, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                ModelState.AddModelError("rejectAbove", "Enter the refusal threshold as a number such as 0.95, or leave it empty to never refuse.");
                return await RenderAsync(cancellationToken);
            }

            reject = parsed;
        }

        var input = new AiSettingsInput
        {
            Kind = kind,
            Url = Form.Url,
            Model = Form.Model,
            ApiKey = apiKey,
            SpamOn = Form.SpamOn,
            Scoring = Form.Shadow ? MailAiScoring.Shadow : MailAiScoring.Automatic,
            RejectAbove = reject,
            SummariesOn = Form.SummariesOn,
            TranscriptionUrl = Form.TranscriptionUrl,
            TranscriptionModel = Form.TranscriptionModel,
            TranscriptionApiKey = transcriptionApiKey,
        };
        Result<AiApplyOutcome> applied = await applySettings.ExecuteAsync(input, cancellationToken);
        if (!applied.IsSuccess)
        {
            return Fail(applied.Error) ?? await RenderAsync(cancellationToken);
        }

        AiApplyOutcome outcome = applied.Value;
        if (outcome.Mail.IsSuccess && outcome.Groupware.IsSuccess)
        {
            Notice = AppliedNotice(input, outcome);
            return RedirectToPage();
        }

        foreach ((string side, Result result) in new[] { ("Mail server", outcome.Mail), ("Nextcloud", outcome.Groupware) })
        {
            if (!result.IsSuccess)
            {
                ModelState.AddModelError(result.Error.Target ?? string.Empty, $"{side}: {result.Error.Message}");
            }
        }

        return await RenderAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostTurnOffAsync(bool confirm, CancellationToken cancellationToken)
    {
        if (!confirm)
        {
            ModelState.AddModelError(string.Empty, "Tick the box to confirm turning AI off.");
            return await RenderAsync(cancellationToken);
        }

        Result<AiApplyOutcome> applied = await applySettings.ExecuteAsync(new AiSettingsInput(), cancellationToken);
        if (!applied.IsSuccess)
        {
            return Fail(applied.Error) ?? await RenderAsync(cancellationToken);
        }

        if (applied.Value is { Mail.IsSuccess: true, Groupware.IsSuccess: true })
        {
            Notice = "AI is off: the mail server no longer classifies with it and Nextcloud no longer transcribes recordings.";
            return RedirectToPage();
        }

        foreach (Result result in new[] { applied.Value.Mail, applied.Value.Groupware }.Where(static r => !r.IsSuccess))
        {
            ModelState.AddModelError(string.Empty, result.Error!.Message);
        }

        return await RenderAsync(cancellationToken);
    }

    /// <summary>What the admin is told after a successful apply.</summary>
    internal static string AppliedNotice(AiSettingsInput input, AiApplyOutcome outcome)
    {
        var parts = new List<string>();
        parts.Add(outcome.MailMode switch
        {
            MailAiMode.Native when outcome.Probe is { Ran: false } =>
                "The mail server took the settings, but its AI stage did not run on a test message: check its Enterprise licence and that it reaches the service.",
            MailAiMode.Native => "The mail server classifies inbound mail with its own AI stage" + (input.Scoring == MailAiScoring.Shadow ? ", logging verdicts without scoring them." : "."),
            MailAiMode.Hook => "The mail server sends inbound mail to Nightware's classifier; mail it judges junk goes to Junk" + (input.RejectAbove is { } r ? $", and phishing or malware at {r:0.##} confidence or more is refused." : "."),
            _ => "The mail server does not classify with AI.",
        });
        if (outcome.JunkFiling is { } filing)
        {
            parts.Add(filing.IsSuccess
                ? JunkFilingNotice(filing.Value)
                : $"Mailboxes could not be set to file junk: {filing.Error!.Message} Apply again to retry.");
        }

        parts.Add(input.TranscriptionUrl is null or { Length: 0 }
            ? "Nextcloud does not transcribe recordings."
            : input.SummariesOn ? "Nextcloud transcribes and summarises call recordings." : "Nextcloud transcribes call recordings.");
        return string.Join(" ", parts);
    }

    internal static string JunkFilingNotice(JunkFilingReport report)
    {
        string notice = $"{report.Ensured} {(report.Ensured == 1 ? "mailbox files" : "mailboxes file")} junk verdicts into Junk.";
        if (report.OwnFilter.Count > 0)
        {
            notice += $" These keep their own mail filter and do not: {string.Join(", ", report.OwnFilter)}.";
        }

        if (report.Failed.Count > 0)
        {
            notice += $" These could not be set; apply again to retry: {string.Join(", ", report.Failed)}.";
        }

        return notice;
    }

    private async Task<IActionResult> RenderAsync(CancellationToken cancellationToken) =>
        await LoadAsync(cancellationToken) ?? Page();

    private async Task<IActionResult?> LoadAsync(CancellationToken cancellationToken)
    {
        if (!TryGet(await getSettings.ExecuteAsync(cancellationToken), out AiOverview overview, out IActionResult? failure))
        {
            return failure;
        }

        Overview = overview;
        return null;
    }
}

/// <summary>The page's form, without keys.</summary>
public sealed class AiForm
{
    public string Kind { get; set; } = AiProviderKind.Ollama.Key();

    public string? Url { get; set; }

    public string? Model { get; set; }

    public bool SpamOn { get; set; }

    public bool Shadow { get; set; }

    public string? RejectAbove { get; set; } = SpamHookConfig.DefaultRejectAbove.ToString("0.##", CultureInfo.InvariantCulture);

    public bool SummariesOn { get; set; }

    public string? TranscriptionUrl { get; set; }

    public string? TranscriptionModel { get; set; }

    /// <summary>The form as the backends have it now.</summary>
    public static AiForm From(AiOverview overview)
    {
        ArgumentNullException.ThrowIfNull(overview);
        var form = new AiForm();
        if (overview.Service is { } service)
        {
            form.Kind = service.Kind.Key();
            form.Url = service.Url?.AbsoluteUri.TrimEnd('/');
            form.Model = service.Model;
        }

        if (overview.Mail.IsSuccess)
        {
            MailAiView mail = overview.Mail.Value;
            form.SpamOn = mail.Mode != MailAiMode.Off;
            form.Shadow = mail.Scoring == MailAiScoring.Shadow;
            if (mail.Mode == MailAiMode.Hook)
            {
                form.RejectAbove = mail.RejectAbove?.ToString("0.##", CultureInfo.InvariantCulture);
            }
        }

        if (overview.Groupware.IsSuccess)
        {
            GroupwareAiState nextcloud = overview.Groupware.Value;
            form.SummariesOn = nextcloud.SummariesOn;
            if (nextcloud.TranscriptsOn && nextcloud.Transcription is { } transcription)
            {
                form.TranscriptionUrl = transcription.Url.AbsoluteUri.TrimEnd('/');
                form.TranscriptionModel = transcription.Model;
            }
        }

        return form;
    }
}
