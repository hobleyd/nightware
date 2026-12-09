using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Ai;

/// <summary>Stalwart's side as the page shows it: the hook's configuration unsealed, never its key.</summary>
public sealed record MailAiView(bool Licensed, MailAiMode Mode)
{
    public AiEndpoint? Endpoint { get; init; }

    public bool HasApiKey { get; init; }

    public MailAiScoring Scoring { get; init; } = MailAiScoring.Automatic;

    /// <summary>The hook's refusal threshold; null never refuses (hook mode only).</summary>
    public double? RejectAbove { get; init; }

    /// <summary>The hook is there but its configuration does not open (the console's key ring changed): apply again.</summary>
    public bool HookUnreadable { get; init; }
}

/// <summary>Both backends as read, each on its own (one being down does not hide the other).</summary>
public sealed record AiOverview(Result<MailAiView> Mail, Result<GroupwareAiState> Groupware)
{
    /// <summary>The service the form starts from: the mail server's, else the one Nextcloud summarises with.</summary>
    public AiEndpoint? Service
    {
        get
        {
            if (Mail.IsSuccess && Mail.Value.Endpoint is { } mail)
            {
                return mail;
            }

            return Groupware.IsSuccess && Groupware.Value is { ServiceUrl: { } url, SummaryModel: { } model }
                ? FromOpenAiBase(url, model)
                : null;
        }
    }

    /// <summary>Nextcloud summarises with a service other than the mail server's (both configured).</summary>
    public bool GroupwareDiffers =>
        Mail.IsSuccess && Mail.Value.Endpoint is { } mail
        && Groupware.IsSuccess && Groupware.Value is { SummariesOn: true, ServiceUrl: { } url, SummaryModel: { } model }
        && (!mail.Kind.ServesNextcloud()
            || !string.Equals(mail.Kind.OpenAiBase(mail.Url)?.AbsoluteUri.TrimEnd('/'), url.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(mail.Model, model, StringComparison.Ordinal));

    /// <summary>An OpenAI-compatible base as the form's service: Ollama's <c>/v1</c> on its usual port reads back as Ollama.</summary>
    internal static AiEndpoint FromOpenAiBase(Uri url, string model)
    {
        string text = url.AbsoluteUri.TrimEnd('/');
        return url.Port == 11434 && text.EndsWith("/v1", StringComparison.Ordinal)
            ? new AiEndpoint(AiProviderKind.Ollama, new Uri(text[..^3]), model)
            : new AiEndpoint(AiProviderKind.OpenAiCompatible, url, model);
    }
}

/// <summary>Reads the AI configuration from Stalwart and Nextcloud (global admins only).</summary>
public sealed class GetAiSettings(IAdminActor actor, IMailAi mail, IGroupwareAi groupware, ISecretSealer sealer)
{
    public async Task<Result<AiOverview>> ExecuteAsync(CancellationToken cancellationToken)
    {
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        if (!allowed.IsSuccess)
        {
            return allowed.Error;
        }

        Task<Result<MailAiState>> mailRead = mail.GetAsync(cancellationToken);
        Task<Result<GroupwareAiState>> groupwareRead = groupware.GetAsync(cancellationToken);
        await Task.WhenAll(mailRead, groupwareRead).ConfigureAwait(false);
        return new AiOverview(mailRead.Result.Map(View), groupwareRead.Result);
    }

    internal MailAiView View(MailAiState state)
    {
        if (state.Mode != MailAiMode.Hook)
        {
            return new MailAiView(state.Licensed, state.Mode)
            {
                Endpoint = state.Mode == MailAiMode.Native ? state.NativeEndpoint : null,
                HasApiKey = state.Mode == MailAiMode.Native && state.NativeHasApiKey,
                Scoring = state.Scoring,
            };
        }

        SpamHookConfig? config = SpamHookConfig.Unseal(sealer, state.SealedHookConfig);
        return config is null
            ? new MailAiView(state.Licensed, MailAiMode.Hook) { HookUnreadable = true }
            : new MailAiView(state.Licensed, MailAiMode.Hook)
            {
                Endpoint = config.Endpoint,
                HasApiKey = config.ApiKey is not null,
                RejectAbove = config.RejectAbove,
            };
    }
}

/// <summary>What the admin submitted. Blank keys keep the stored ones while the service's kind and URL stay the same.</summary>
public sealed record AiSettingsInput
{
    public AiProviderKind Kind { get; init; } = AiProviderKind.Ollama;

    public string? Url { get; init; }

    public string? Model { get; init; }

    public string? ApiKey { get; init; }

    public bool SpamOn { get; init; }

    public MailAiScoring Scoring { get; init; } = MailAiScoring.Automatic;

    public double? RejectAbove { get; init; }

    public bool SummariesOn { get; init; }

    public string? TranscriptionUrl { get; init; }

    public string? TranscriptionModel { get; init; }

    public string? TranscriptionApiKey { get; init; }
}

/// <summary>How each backend took the change; one failing leaves the other applied (ADR 0010 D1).</summary>
public sealed record AiApplyOutcome(Result Mail, Result Groupware, MailAiMode MailMode)
{
    /// <summary>The native stage's answer to a sample message, when it was checked.</summary>
    public MailAiProbe? Probe { get; init; }

    /// <summary>Which mailboxes file the hook's junk verdicts into Junk (hook mode), or why that could not be done.</summary>
    public Result<JunkFilingReport>? JunkFiling { get; init; }
}

/// <summary>
/// Applies the AI page to Stalwart, then Nextcloud (global admins only). Stalwart gets its own AI stage when it is
/// licensed and the Nightware hook otherwise; Nextcloud gets transcripts, and summaries when the service speaks
/// OpenAI-compatible chat. Nothing is rolled back: the page shows each side's outcome.
/// </summary>
public sealed class ApplyAiSettings(
    IAdminActor actor,
    IMailAi mail,
    IGroupwareAi groupware,
    ISecretSealer sealer,
    AiOptions options,
    IMailboxJunkFiling junkFiling,
    IAuditLog audit,
    IAiModelCatalog catalog)
{
    public async Task<Result<AiApplyOutcome>> ExecuteAsync(AiSettingsInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        if (!allowed.IsSuccess)
        {
            return allowed.Error;
        }

        Result<Validated> valid = Validate(input);
        if (!valid.IsSuccess)
        {
            return valid.Error;
        }

        Validated v = valid.Value;
        Result<MailAiState> mailState = await mail.GetAsync(cancellationToken).ConfigureAwait(false);
        Result<GroupwareAiState> groupwareState = await groupware.GetAsync(cancellationToken).ConfigureAwait(false);

        (Result mailResult, MailAiMode mode, MailAiProbe? probe) = await ApplyMailAsync(input, v, mailState, cancellationToken).ConfigureAwait(false);
        Result groupwareResult = await ApplyGroupwareAsync(input, v, groupwareState, cancellationToken).ConfigureAwait(false);
        Result<JunkFilingReport>? filing = mode == MailAiMode.Hook && mailResult.IsSuccess
            ? await junkFiling.EnsureAllAsync(cancellationToken).ConfigureAwait(false)
            : (Result<JunkFilingReport>?)null;

        audit.Record(new AuditEvent("ai.settings", actor.Current.UserId, mailResult.IsSuccess && groupwareResult.IsSuccess)
        {
            Details = new Dictionary<string, string?>
            {
                ["kind"] = v.Endpoint?.Kind.Key(),
                ["url"] = v.Endpoint?.Url?.AbsoluteUri,
                ["model"] = v.Endpoint?.Model,
                ["mail"] = mode.ToString(),
                ["transcription"] = v.Transcription?.Url.AbsoluteUri,
                ["summaries"] = (v.Transcription is not null && input.SummariesOn).ToString(),
            },
        });
        return new AiApplyOutcome(mailResult, groupwareResult, mode) { Probe = probe, JunkFiling = filing };
    }

    private async Task<(Result Result, MailAiMode Mode, MailAiProbe? Probe)> ApplyMailAsync(
        AiSettingsInput input, Validated v, Result<MailAiState> state, CancellationToken cancellationToken)
    {
        if (!state.IsSuccess)
        {
            return (Result.Failure(state.Error), MailAiMode.Off, null);
        }

        MailAiState current = state.Value;
        if (!input.SpamOn || v.Endpoint is not { } endpoint)
        {
            return (await mail.TurnOffAsync(cancellationToken).ConfigureAwait(false), MailAiMode.Off, null);
        }

        string? typed = Blank(input.ApiKey) ? null : input.ApiKey!.Trim();
        if (current.Licensed)
        {
            if (endpoint.Model.Length == 0)
            {
                // Stalwart's AI stage must be told a model; laya-mlx's bridge names the one it serves.
                Result<IReadOnlyList<string>> served = await catalog.ListAsync(endpoint.Kind, endpoint.Url, typed, cancellationToken).ConfigureAwait(false);
                if (!served.IsSuccess)
                {
                    return (Result.Failure(served.Error), MailAiMode.Native, null);
                }

                endpoint = endpoint with { Model = served.Value[0] };
            }

            // Null keeps Stalwart's key, which it never shows, but only for the same model endpoint.
            bool same = current.Mode == MailAiMode.Native && endpoint.Kind == current.NativeEndpoint?.Kind && SameUrl(endpoint.Url, current.NativeEndpoint.Url);
            string? key = typed ?? (same ? null : string.Empty);
            Result native = await mail.UseNativeAsync(new NativeMailAi(endpoint, key, input.Scoring), cancellationToken).ConfigureAwait(false);
            MailAiProbe? probe = null;
            if (native.IsSuccess)
            {
                Result<MailAiProbe> probed = await mail.ProbeAsync(cancellationToken).ConfigureAwait(false);
                probe = probed.IsSuccess ? probed.Value : null;
            }

            return (native, MailAiMode.Native, probe);
        }

        SpamHookConfig? previous = current.Mode == MailAiMode.Hook ? SpamHookConfig.Unseal(sealer, current.SealedHookConfig) : null;
        string? hookKey = typed;
        if (hookKey is null && previous is not null && previous.Kind == endpoint.Kind && SameUrl(previous.Url, endpoint.Url))
        {
            hookKey = previous.ApiKey;
        }
        else if (hookKey is null && current.Mode == MailAiMode.Native && current.NativeHasApiKey)
        {
            // Stalwart never returns its model's key, so the hook cannot inherit it.
            return (Result.Failure(Error.Validation("Stalwart is no longer licensed for its own AI stage, so the console runs the classifier itself: enter the API key again.", "apiKey")), MailAiMode.Hook, null);
        }

        var config = new SpamHookConfig(endpoint.Kind, endpoint.Url, endpoint.Model, hookKey) { RejectAbove = input.RejectAbove };
        Result hook = await mail.UseHookAsync(new MailAiHook(options.SpamHookUrl, config.Seal(sealer), [.. options.SkipNetworks]), cancellationToken).ConfigureAwait(false);
        return (hook, MailAiMode.Hook, null);
    }

    private async Task<Result> ApplyGroupwareAsync(AiSettingsInput input, Validated v, Result<GroupwareAiState> state, CancellationToken cancellationToken)
    {
        if (!state.IsSuccess)
        {
            return Result.Failure(state.Error);
        }

        if (v.Transcription is not { } transcription)
        {
            return await groupware.TurnOffAsync(cancellationToken).ConfigureAwait(false);
        }

        GroupwareAiState current = state.Value;
        bool summaries = input.SummariesOn && v.Endpoint is { } e && e.Kind.ServesNextcloud();
        Uri serviceUrl = summaries ? v.Endpoint!.Kind.OpenAiBase(v.Endpoint.Url)! : transcription.Url;

        // Without summaries Nextcloud's service URL is the transcription server's, and so is its key.
        string? typedKey = summaries ? input.ApiKey : input.TranscriptionApiKey;
        string? key = !Blank(typedKey) ? typedKey!.Trim() : SameUrl(current.ServiceUrl, serviceUrl) ? null : string.Empty;
        string? transcriptionKey = !Blank(input.TranscriptionApiKey)
            ? input.TranscriptionApiKey!.Trim()
            : SameUrl(current.Transcription?.Url, transcription.Url) ? null : string.Empty;

        return await groupware.ApplyAsync(
            new GroupwareAiChange(serviceUrl, summaries ? v.Endpoint!.Model : null, key, transcription, transcriptionKey),
            cancellationToken).ConfigureAwait(false);
    }

    internal static Result<Validated> Validate(AiSettingsInput input)
    {
        AiEndpoint? endpoint = null;
        bool needsService = input.SpamOn || input.SummariesOn;
        if (needsService)
        {
            if (input.Kind.NeedsModel() && Blank(input.Model))
            {
                return Error.Validation("Choose the model the service should use.", "model");
            }

            Uri? url = null;
            if (!Blank(input.Url))
            {
                if (!TryHttpUrl(input.Url!, out url))
                {
                    return Error.Validation("Enter the service's base URL as http(s)://host[:port][/path].", "url");
                }
            }
            else if (input.Kind.NeedsUrl())
            {
                return Error.Validation($"Enter the {input.Kind.Name()} server's base URL, as the mail server and Nextcloud containers reach it.", "url");
            }

            // laya-mlx serves one model: whatever was posted for it is ignored.
            endpoint = new AiEndpoint(input.Kind, url, input.Kind.NeedsModel() ? input.Model!.Trim() : string.Empty);
        }

        if (input.RejectAbove is { } reject && (double.IsNaN(reject) || reject < 0.5 || reject > 1))
        {
            return Error.Validation("The refusal threshold is a confidence between 0.5 and 1, or empty to never refuse.", "rejectAbove");
        }

        AiTranscription? transcription = null;
        bool hasUrl = !Blank(input.TranscriptionUrl);
        bool hasModel = !Blank(input.TranscriptionModel);
        if (hasUrl != hasModel)
        {
            return Error.Validation("Enter both the transcription server's URL and its model, or neither to turn transcripts off.", hasUrl ? "transcriptionModel" : "transcriptionUrl");
        }

        if (hasUrl)
        {
            if (!TryHttpUrl(input.TranscriptionUrl!, out Uri? sttUrl))
            {
                return Error.Validation("Enter the transcription server's base URL as http(s)://host[:port]/v1.", "transcriptionUrl");
            }

            transcription = new AiTranscription(sttUrl!, input.TranscriptionModel!.Trim());
        }

        if (input.SummariesOn)
        {
            if (!input.Kind.ServesNextcloud())
            {
                return Error.Validation($"Nextcloud summarises with an OpenAI-compatible chat model; {input.Kind.Name()} cannot be used for summaries.", "summariesOn");
            }

            if (transcription is null)
            {
                return Error.Validation("Talk summarises a recording's transcript: configure transcription to turn summaries on.", "summariesOn");
            }
        }

        return new Validated(endpoint, transcription);
    }

    private static bool TryHttpUrl(string text, out Uri? url) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out url) && url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment);

    private static bool SameUrl(Uri? a, Uri? b) =>
        string.Equals(a?.AbsoluteUri.TrimEnd('/'), b?.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    internal sealed record Validated(AiEndpoint? Endpoint, AiTranscription? Transcription);
}
