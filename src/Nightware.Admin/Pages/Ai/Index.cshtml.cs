using System.Globalization;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

using Nightware.Application.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;
using Nightware.Hosting.Http;

namespace Nightware.Admin.Pages.Ai;

/// <summary>
/// The AI service the stack uses (ADR 0010), global admins only, in three parts: the service itself; Mail, which
/// classifies inbound mail with the mail server's built-in filter alone or with the service too (through Stalwart's own
/// AI stage when licensed, Nightware's hook otherwise); and Call recordings, Nextcloud's transcripts and summaries. Read
/// from both backends on every visit; keys are entered, never shown. The page runs one script of its own
/// (<c>js/ai-settings.js</c>: the model list and fields that depend on the kind); without it, "Find models" reloads the
/// page with the list.
/// </summary>
public sealed class IndexModel(
    IAdminActor actor, GetAiSettings getSettings, ApplyAiSettings applySettings, ListAiModels listModels, TestAiService testService, IOptions<SecurityHeadersOptions> headers)
    : ConsolePageModel(actor)
{
    public AiOverview Overview { get; private set; } = null!;

    /// <summary>The models the service listed, when the page was reloaded to find them; empty otherwise.</summary>
    public IReadOnlyList<string> Models { get; private set; } = [];

    /// <summary>A test's outcome in words, when the page was reloaded to test a service (<c>llm</c> or <c>type1</c>).</summary>
    public (string Slot, string Message)? Tested { get; private set; }

    /// <summary>
    /// Tests the LLM or the Type 1 model as entered: it classifies a sample phishing message as the spam hook would. Asked
    /// by the page's script (<c>Accept: application/json</c>) or by the Test button without it (the page again).
    /// </summary>
    public async Task<IActionResult> OnPostTestAsync(string? slot, string? llmApiKey, string? typeOneApiKey, CancellationToken cancellationToken)
    {
        bool typeOne = slot == "type1";
        Result<AiServiceTest> tested = typeOne
            ? await testService.ExecuteAsync(AiProviderKind.TypeSafe.Key(), Form.TypeOneUrl, null, typeOneApiKey, cancellationToken)
            : await testService.ExecuteAsync(Form.LlmKind, Form.LlmUrl, Form.LlmModel, llmApiKey, cancellationToken);
        if (!tested.IsSuccess && tested.Error.Kind == ErrorKind.Forbidden)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        string message = tested.IsSuccess ? TestMessage(tested.Value) : $"Not working: {tested.Error.Message}";
        if (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonResult(new { ok = tested.IsSuccess && tested.Value.Recognised, message });
        }

        Tested = (typeOne ? "type1" : "llm", message);
        return await RenderAsync(cancellationToken);
    }

    /// <summary>A test's outcome in words: what the service said about the phishing sample, and how fast.</summary>
    public static string TestMessage(AiServiceTest test)
    {
        ArgumentNullException.ThrowIfNull(test);
        string took = test.Took.TotalSeconds.ToString(test.Took.TotalSeconds < 10 ? "0.0" : "0", CultureInfo.InvariantCulture);
        string said = string.Create(CultureInfo.InvariantCulture, $"{test.Category.Replace('_', ' ')} ({test.Confidence:0.00})");
        return test.Recognised
            ? $"Working: it called the sample phishing message {said} in {took} s."
            : $"It answered in {took} s, but called the sample phishing message {said}: it may not suit spam detection.";
    }

    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        HttpContext.Items[SecurityHeadersMiddleware.ContentSecurityPolicyItem] = AllowOwnScript(headers.Value.ContentSecurityPolicy);
        base.OnPageHandlerExecuting(context);
    }

    /// <summary>The console's policy with this origin's scripts and calls allowed (never inline script), for the page's own file.</summary>
    internal static string AllowOwnScript(string policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var directives = policy.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static d => !d.StartsWith("script-src ", StringComparison.Ordinal) && !d.StartsWith("connect-src ", StringComparison.Ordinal))
            .ToList();
        directives.InsertRange(1, ["script-src 'self'", "connect-src 'self'"]);
        return string.Join("; ", directives);
    }

    /// <summary>
    /// The service's models. Asked by the page's script (<c>Accept: application/json</c>: the names, or the reason they
    /// could not be listed), or by the "Find models" button without it (the page again, with a model list).
    /// </summary>
    public async Task<IActionResult> OnPostModelsAsync(string? kind, string? url, string? apiKey, string? llmApiKey, CancellationToken cancellationToken)
    {
        // The script names the service; the "Find models" button posts the whole form, whose LLM is asked.
        Result<IReadOnlyList<string>> models = await listModels.ExecuteAsync(
            kind ?? Form.LlmKind, url ?? Form.LlmUrl, apiKey ?? llmApiKey, cancellationToken);
        bool wantsJson = Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
        if (wantsJson)
        {
            if (!models.IsSuccess && models.Error.Kind == ErrorKind.Forbidden)
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            return models.IsSuccess ? new JsonResult(new { models = models.Value }) : new JsonResult(new { error = models.Error.Message });
        }

        if (!models.IsSuccess)
        {
            return Fail(models.Error) ?? await RenderAsync(cancellationToken);
        }

        Models = models.Value;
        return await RenderAsync(cancellationToken);
    }

    /// <summary>What reads inbound mail, in words: the mail server's built-in filter, and the AI service when one is used.</summary>
    public static string MailStatus(MailAiView mail)
    {
        ArgumentNullException.ThrowIfNull(mail);
        string service = mail.Endpoint is { } e ? ServiceName(e) : "the AI service";
        return mail.Mode switch
        {
            MailAiMode.Hook when mail.HookUnreadable => "The mail server's built-in spam filter, plus an AI service whose settings this console can no longer read",
            MailAiMode.Hook => $"The mail server's built-in spam filter, plus {service} through Nightware's classifier",
            MailAiMode.Native => $"The mail server's built-in spam filter, plus {service} through Stalwart's own AI stage"
                + (mail.Scoring == MailAiScoring.Shadow ? " (shadow: verdicts are logged, not scored)" : string.Empty),
            _ => "The mail server's built-in spam filter only",
        };
    }

    /// <summary>A service as people name it: kind, model (laya-mlx names none) and where it is.</summary>
    public static string ServiceName(AiEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        string model = endpoint.Model.Length > 0 ? $" {endpoint.Model}" : string.Empty;
        string at = endpoint.Url is { } url ? $" at {url.AbsoluteUri.TrimEnd('/')}" : string.Empty;
        return $"{endpoint.Kind.Name()}{model}{at}";
    }

    /// <summary>The form's non-secret fields, kept across a failed post.</summary>
    [BindProperty]
    public AiForm Form { get; set; } = new();

    /// <summary>The kinds of LLM (laya-mlx is the Type 1 model, set up on its own).</summary>
    public IReadOnlyList<AiProviderKind> Kinds => [.. AiProviderKinds.All.Where(static k => k != AiProviderKind.TypeSafe)];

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
    public async Task<IActionResult> OnPostApplyAsync(string? llmApiKey, string? typeOneApiKey, string? transcriptionApiKey, CancellationToken cancellationToken)
    {
        if (!AiProviderKinds.TryParse(Form.LlmKind, out AiProviderKind kind) || kind == AiProviderKind.TypeSafe)
        {
            ModelState.AddModelError(string.Empty, "Choose the kind of LLM from the list.");
            return await RenderAsync(cancellationToken);
        }

        if (!TryThreshold(Form.LlmRejectAbove, "llmRejectAbove", out double? llmReject) || !TryThreshold(Form.TypeOneRejectAbove, "typeOneRejectAbove", out double? typeOneReject))
        {
            return await RenderAsync(cancellationToken);
        }

        var input = new AiSettingsInput
        {
            LlmKind = kind,
            LlmUrl = Form.LlmUrl,
            LlmModel = Form.LlmModel,
            LlmApiKey = llmApiKey,
            LlmRejectAbove = llmReject,
            TypeOneUrl = Form.TypeOneUrl,
            TypeOneApiKey = typeOneApiKey,
            TypeOneRejectAbove = typeOneReject,
            Mail = AiForm.ParseMail(Form.Mail),
            Scoring = Form.Shadow ? MailAiScoring.Shadow : MailAiScoring.Automatic,
            SummariesOn = Form.SummariesOn,
            TranscriptionOn = Form.TranscriptionOn,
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
            Notice = "Saved. " + AppliedNotice(input, outcome);
            return RedirectToPage(null, null, null, "saved");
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

    private bool TryThreshold(string? text, string target, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            value = parsed;
            return true;
        }

        ModelState.AddModelError(target, "Enter the refusal threshold as a number such as 0.95, or leave it empty to never refuse.");
        return false;
    }

    public async Task<IActionResult> OnPostTurnOffAsync(bool confirm, CancellationToken cancellationToken)
    {
        if (!confirm)
        {
            ModelState.AddModelError(string.Empty, "Tick the box to confirm forgetting the AI services.");
            return await RenderAsync(cancellationToken);
        }

        Result<AiApplyOutcome> applied = await applySettings.ExecuteAsync(new AiSettingsInput(), cancellationToken);
        if (!applied.IsSuccess)
        {
            return Fail(applied.Error) ?? await RenderAsync(cancellationToken);
        }

        if (applied.Value is { Mail.IsSuccess: true, Groupware.IsSuccess: true })
        {
            Notice = "The AI services are forgotten: mail uses the built-in spam filter only, and Nextcloud no longer transcribes recordings.";
            return RedirectToPage(null, null, null, "saved");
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
            MailAiMode.Hook => $"The mail server sends inbound mail to Nightware's classifier, using the {(input.Mail == MailClassifier.TypeOne ? "Type 1 model" : "LLM")}; mail it judges junk goes to Junk"
                + ((input.Mail == MailClassifier.TypeOne ? input.TypeOneRejectAbove : input.LlmRejectAbove) is { } r ? $", and phishing or malware at {r:0.##} confidence or more is refused." : "."),
            _ => "Inbound mail is classified by the mail server's built-in spam filter only.",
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
    public string LlmKind { get; set; } = AiProviderKind.Ollama.Key();

    public string? LlmUrl { get; set; }

    public string? LlmModel { get; set; }

    public string? LlmRejectAbove { get; set; }

    public string? TypeOneUrl { get; set; }

    public string? TypeOneRejectAbove { get; set; }

    /// <summary><c>builtin</c>, <c>llm</c> or <c>type1</c>.</summary>
    public string Mail { get; set; } = "builtin";

    public bool Shadow { get; set; }

    public bool SummariesOn { get; set; }

    public bool TranscriptionOn { get; set; }

    public string? TranscriptionUrl { get; set; }

    public string? TranscriptionModel { get; set; }

    public static MailClassifier ParseMail(string? value) => value switch
    {
        "llm" => MailClassifier.Llm,
        "type1" => MailClassifier.TypeOne,
        _ => MailClassifier.BuiltIn,
    };

    public static string MailKey(MailClassifier mail) => mail switch
    {
        MailClassifier.Llm => "llm",
        MailClassifier.TypeOne => "type1",
        _ => "builtin",
    };

    /// <summary>The form as the backends have it now.</summary>
    public static AiForm From(AiOverview overview)
    {
        ArgumentNullException.ThrowIfNull(overview);
        var form = new AiForm();
        if (overview.Llm is { } llm)
        {
            form.LlmKind = llm.Kind.Key();
            form.LlmUrl = llm.Url?.AbsoluteUri.TrimEnd('/');
            form.LlmModel = llm.Model;
        }

        if (overview.Mail.IsSuccess)
        {
            MailAiView mail = overview.Mail.Value;
            form.TypeOneUrl = mail.TypeOne?.Url?.AbsoluteUri.TrimEnd('/');
            form.LlmRejectAbove = mail.LlmRejectAbove?.ToString("0.##", CultureInfo.InvariantCulture);
            form.TypeOneRejectAbove = mail.TypeOneRejectAbove?.ToString("0.##", CultureInfo.InvariantCulture);
            form.Mail = MailKey(mail.Mail);
            form.Shadow = mail.Scoring == MailAiScoring.Shadow;
            if (mail.Transcription is { } kept)
            {
                form.TranscriptionUrl = kept.Url.AbsoluteUri.TrimEnd('/');
                form.TranscriptionModel = kept.Model;
            }
        }

        if (overview.Groupware.IsSuccess)
        {
            GroupwareAiState nextcloud = overview.Groupware.Value;
            form.SummariesOn = nextcloud.SummariesOn;
            form.TranscriptionOn = nextcloud.TranscriptsOn;
            if (nextcloud.TranscriptsOn && nextcloud.Transcription is { } transcription)
            {
                form.TranscriptionUrl = transcription.Url.AbsoluteUri.TrimEnd('/');
                form.TranscriptionModel = transcription.Model;
            }
        }

        return form;
    }
}
