using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Ai;

/// <summary>
/// The mail server's side as the page shows it: both AI services as kept (never their keys), which one mail is set to use,
/// and what actually reads mail now (<see cref="Mode"/>: the built-in filter alone, the Nightware hook, or Stalwart's own
/// AI stage).
/// </summary>
public sealed record MailAiView(bool Licensed, MailAiMode Mode)
{
    public AiEndpoint? Llm { get; init; }

    public bool LlmHasKey { get; init; }

    public double? LlmRejectAbove { get; init; }

    public AiEndpoint? TypeOne { get; init; }

    public bool TypeOneHasKey { get; init; }

    public double? TypeOneRejectAbove { get; init; }

    /// <summary>The service mail is set to use.</summary>
    public MailClassifier Mail { get; init; } = MailClassifier.BuiltIn;

    /// <summary>The transcription server as kept (Nextcloud may not be using it now).</summary>
    public AiTranscription? Transcription { get; init; }

    public bool TranscriptionHasKey { get; init; }

    public MailAiScoring Scoring { get; init; } = MailAiScoring.Automatic;

    /// <summary>The services' settings are there but do not open (the console's key ring changed): enter them and apply again.</summary>
    public bool HookUnreadable { get; init; }

    /// <summary>The service mail uses now, or null for the built-in filter alone.</summary>
    public AiEndpoint? Endpoint => Mode == MailAiMode.Off ? null : Mail == MailClassifier.TypeOne ? TypeOne : Llm;
}

/// <summary>Both backends as read, each on its own (one being down does not hide the other).</summary>
public sealed record AiOverview(Result<MailAiView> Mail, Result<GroupwareAiState> Groupware)
{
    /// <summary>The LLM the form starts from: the one the mail server keeps, else the one Nextcloud summarises with.</summary>
    public AiEndpoint? Llm
    {
        get
        {
            if (Mail.IsSuccess && Mail.Value.Llm is { } llm)
            {
                return llm;
            }

            return Groupware.IsSuccess && Groupware.Value is { ServiceUrl: { } url, SummaryModel: { } model }
                ? FromOpenAiBase(url, model)
                : null;
        }
    }

    /// <summary>Nextcloud summarises with a service other than the LLM the mail server keeps (both known).</summary>
    public bool GroupwareDiffers =>
        Mail.IsSuccess && Mail.Value.Llm is { } llm
        && Groupware.IsSuccess && Groupware.Value is { SummariesOn: true, ServiceUrl: { } url, SummaryModel: { } model }
        && (!llm.Kind.ServesNextcloud()
            || !string.Equals(llm.Kind.OpenAiBase(llm.Url)?.AbsoluteUri.TrimEnd('/'), url.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(llm.Model, model, StringComparison.Ordinal));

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
        var view = new MailAiView(state.Licensed, state.Mode) { Scoring = state.Scoring };
        if (state.SealedHookConfig is not null)
        {
            AiServicesConfig? services = AiServicesConfig.Unseal(sealer, state.SealedHookConfig);
            if (services is null)
            {
                return view with { HookUnreadable = true };
            }

            view = view with
            {
                Llm = services.Llm?.Endpoint,
                LlmHasKey = services.Llm?.ApiKey is not null,
                LlmRejectAbove = services.Llm?.RejectAbove,
                TypeOne = services.TypeOne?.Endpoint,
                TypeOneHasKey = services.TypeOne?.ApiKey is not null,
                TypeOneRejectAbove = services.TypeOne?.RejectAbove,
                Mail = services.Mail,
                Transcription = services.Transcription?.Server,
                TranscriptionHasKey = services.Transcription?.ApiKey is not null,
            };
        }

        // Stalwart's own stage set up before the services were kept beside it: its model is the one mail uses.
        if (state.Mode == MailAiMode.Native && state.NativeEndpoint is { } native && view.Llm is null && view.TypeOne is null)
        {
            view = native.Kind == AiProviderKind.TypeSafe
                ? view with { TypeOne = native, TypeOneHasKey = state.NativeHasApiKey, Mail = MailClassifier.TypeOne }
                : view with { Llm = native, LlmHasKey = state.NativeHasApiKey, Mail = MailClassifier.Llm };
        }

        return view;
    }
}

/// <summary>
/// What the admin submitted: the LLM, the Type 1 model, what mail uses, and call recordings. Blank keys keep the stored
/// ones while a service's kind and URL stay the same.
/// </summary>
public sealed record AiSettingsInput
{
    public AiProviderKind LlmKind { get; init; } = AiProviderKind.Ollama;

    public string? LlmUrl { get; init; }

    public string? LlmModel { get; init; }

    public string? LlmApiKey { get; init; }

    public double? LlmRejectAbove { get; init; }

    public string? TypeOneUrl { get; init; }

    public string? TypeOneApiKey { get; init; }

    public double? TypeOneRejectAbove { get; init; }

    public MailClassifier Mail { get; init; } = MailClassifier.BuiltIn;

    public MailAiScoring Scoring { get; init; } = MailAiScoring.Automatic;

    /// <summary>Nextcloud summarises transcripts with the LLM.</summary>
    public bool SummariesOn { get; init; }

    /// <summary>Nextcloud transcribes recordings with the transcription server; null: whenever one is given.</summary>
    public bool? TranscriptionOn { get; init; }

    public string? TranscriptionUrl { get; init; }

    public string? TranscriptionModel { get; init; }

    public string? TranscriptionApiKey { get; init; }
}

/// <summary>How each backend took the change; one failing leaves the other applied (ADR 0010 D1).</summary>
public sealed record AiApplyOutcome(Result Mail, Result Groupware, MailAiMode MailMode)
{
    /// <summary>The native stage's answer to a sample message, when it was checked.</summary>
    public MailAiProbe? Probe { get; init; }

    /// <summary>Making every mailbox file junk, when the hook was turned on.</summary>
    public Result<JunkFilingReport>? JunkFiling { get; init; }
}

/// <summary>
/// Applies the AI settings to both backends (ADR 0010, global admins only). Both services, and which one mail uses, are
/// kept sealed in the Nightware hook, switched on only when the hook is what classifies mail. Mail uses the built-in
/// filter alone, or the chosen service through Stalwart's own AI stage when licensed and the hook otherwise. Nextcloud
/// gets transcripts, and summaries with the LLM when it speaks OpenAI-compatible chat. Nothing is rolled back: the page
/// shows each side's outcome. Applying with no service at all forgets them.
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
        AiServicesConfig? stored = mailState.IsSuccess ? AiServicesConfig.Unseal(sealer, mailState.Value.SealedHookConfig) : null;
        AiServicesConfig services = new(
            Slot(v.Llm, input.LlmApiKey, input.LlmRejectAbove, stored?.Llm),
            Slot(v.TypeOne, input.TypeOneApiKey, input.TypeOneRejectAbove, stored?.TypeOne),
            input.Mail)
        {
            Transcription = v.Transcription is { } stt
                ? new AiTranscriptionSlot(stt, !Blank(input.TranscriptionApiKey)
                    ? input.TranscriptionApiKey!.Trim()
                    : stored?.Transcription is { } kept && SameUrl(kept.Server.Url, stt.Url) ? kept.ApiKey : null)
                : null,
        };

        (Result mailResult, MailAiMode mode, MailAiProbe? probe) = await ApplyMailAsync(input, services, mailState, cancellationToken).ConfigureAwait(false);
        Result groupwareResult = await ApplyGroupwareAsync(input, v, services, groupwareState, cancellationToken).ConfigureAwait(false);
        Result<JunkFilingReport>? filing = mode == MailAiMode.Hook && mailResult.IsSuccess
            ? await junkFiling.EnsureAllAsync(cancellationToken).ConfigureAwait(false)
            : (Result<JunkFilingReport>?)null;

        audit.Record(new AuditEvent("ai.settings", actor.Current.UserId, mailResult.IsSuccess && groupwareResult.IsSuccess)
        {
            Details = new Dictionary<string, string?>
            {
                ["llm"] = v.Llm is { } llm ? $"{llm.Kind.Key()} {llm.Model} {llm.Url?.AbsoluteUri}".Trim() : null,
                ["typeOne"] = v.TypeOne?.Url?.AbsoluteUri,
                ["mailUses"] = input.Mail.ToString(),
                ["mail"] = mode.ToString(),
                ["transcription"] = v.TranscriptionOn ? v.Transcription?.Url.AbsoluteUri : null,
                ["summaries"] = (v.TranscriptionOn && input.SummariesOn).ToString(),
            },
        });
        return new AiApplyOutcome(mailResult, groupwareResult, mode) { Probe = probe, JunkFiling = filing };
    }

    /// <summary>A service as kept: the typed key, else the stored one while the kind and URL are the same.</summary>
    private static AiServiceSlot? Slot(AiEndpoint? endpoint, string? typedKey, double? rejectAbove, AiServiceSlot? stored)
    {
        if (endpoint is null)
        {
            return null;
        }

        string? key = !Blank(typedKey)
            ? typedKey!.Trim()
            : stored is not null && stored.Endpoint.Kind == endpoint.Kind && SameUrl(stored.Endpoint.Url, endpoint.Url) ? stored.ApiKey : null;
        return new AiServiceSlot(endpoint, key, rejectAbove);
    }

    private async Task<(Result Result, MailAiMode Mode, MailAiProbe? Probe)> ApplyMailAsync(
        AiSettingsInput input, AiServicesConfig services, Result<MailAiState> state, CancellationToken cancellationToken)
    {
        if (!state.IsSuccess)
        {
            return (Result.Failure(state.Error), MailAiMode.Off, null);
        }

        MailAiState current = state.Value;
        if (services.IsEmpty)
        {
            return (await mail.TurnOffAsync(cancellationToken).ConfigureAwait(false), MailAiMode.Off, null);
        }

        var store = new MailAiHook(options.SpamHookUrl, services.Seal(sealer), [.. options.SkipNetworks]);
        if (services.MailService is not { } used)
        {
            // The built-in filter alone: Stalwart's own stage off, the hook kept switched off with the services.
            Result off = await mail.TurnOffAsync(cancellationToken).ConfigureAwait(false);
            return (off.IsSuccess ? await mail.UseHookAsync(store with { Enabled = false }, cancellationToken).ConfigureAwait(false) : off, MailAiMode.Off, null);
        }

        if (current.Licensed)
        {
            AiEndpoint endpoint = used.Endpoint;
            if (endpoint.Model.Length == 0)
            {
                // Stalwart's AI stage must be told a model; laya-mlx's bridge names the one it serves.
                Result<IReadOnlyList<string>> served = await catalog.ListAsync(endpoint.Kind, endpoint.Url, used.ApiKey, cancellationToken).ConfigureAwait(false);
                if (!served.IsSuccess)
                {
                    return (Result.Failure(served.Error), MailAiMode.Native, null);
                }

                endpoint = endpoint with { Model = served.Value[0] };
            }

            // Null keeps Stalwart's key (which it never shows) for the same endpoint; otherwise the kept key, or none.
            bool same = current.Mode == MailAiMode.Native && endpoint.Kind == current.NativeEndpoint?.Kind && SameUrl(endpoint.Url, current.NativeEndpoint.Url);
            string? key = used.ApiKey ?? (same ? null : string.Empty);
            Result native = await mail.UseNativeAsync(new NativeMailAi(endpoint, key, input.Scoring), cancellationToken).ConfigureAwait(false);
            if (!native.IsSuccess)
            {
                return (native, MailAiMode.Native, null);
            }

            Result kept = await mail.UseHookAsync(store with { Enabled = false }, cancellationToken).ConfigureAwait(false);
            Result<MailAiProbe> probed = await mail.ProbeAsync(cancellationToken).ConfigureAwait(false);
            return (kept, MailAiMode.Native, probed.IsSuccess ? probed.Value : null);
        }

        if (used.ApiKey is null && current.Mode == MailAiMode.Native && current.NativeHasApiKey
            && used.Endpoint.Kind == current.NativeEndpoint?.Kind && SameUrl(used.Endpoint.Url, current.NativeEndpoint.Url))
        {
            // Stalwart never returns its model's key, so the hook cannot inherit it.
            return (Result.Failure(Error.Validation("Stalwart is no longer licensed for its own AI stage, so the console runs the classifier itself: enter the API key again.",
                input.Mail == MailClassifier.TypeOne ? "typeOneApiKey" : "llmApiKey")), MailAiMode.Hook, null);
        }

        return (await mail.UseHookAsync(store, cancellationToken).ConfigureAwait(false), MailAiMode.Hook, null);
    }

    private async Task<Result> ApplyGroupwareAsync(AiSettingsInput input, Validated v, AiServicesConfig services, Result<GroupwareAiState> state, CancellationToken cancellationToken)
    {
        if (!state.IsSuccess)
        {
            return Result.Failure(state.Error);
        }

        if (!v.TranscriptionOn || services.Transcription is not { } stt)
        {
            return await groupware.TurnOffAsync(cancellationToken).ConfigureAwait(false);
        }

        GroupwareAiState current = state.Value;
        AiTranscription transcription = stt.Server;
        bool summaries = input.SummariesOn && services.Llm is { } llm && llm.Endpoint.Kind.ServesNextcloud();
        Uri serviceUrl = summaries ? services.Llm!.Endpoint.Kind.OpenAiBase(services.Llm.Endpoint.Url)! : transcription.Url;

        // Without summaries Nextcloud's service URL is the transcription server's, and so is its key. A key the
        // console keeps is given again; one it does not know is kept by Nextcloud for the same URL, cleared otherwise.
        string? knownKey = summaries ? services.Llm!.ApiKey : stt.ApiKey;
        string? key = knownKey ?? (SameUrl(current.ServiceUrl, serviceUrl) ? null : string.Empty);
        string? transcriptionKey = stt.ApiKey ?? (SameUrl(current.Transcription?.Url, transcription.Url) ? null : string.Empty);

        return await groupware.ApplyAsync(
            new GroupwareAiChange(serviceUrl, summaries ? services.Llm!.Endpoint.Model : null, key, transcription, transcriptionKey),
            cancellationToken).ConfigureAwait(false);
    }

    internal static Result<Validated> Validate(AiSettingsInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.LlmKind == AiProviderKind.TypeSafe)
        {
            return Error.Validation("laya-mlx is the Type 1 model: set it up there, not as the LLM.", "llmKind");
        }

        AiEndpoint? llm = null;
        bool llmGiven = !Blank(input.LlmModel) || !Blank(input.LlmUrl);
        if (llmGiven)
        {
            if (Blank(input.LlmModel))
            {
                return Error.Validation("Choose the LLM's model.", "llmModel");
            }

            Result<Uri?> url = ServiceUrl(input.LlmUrl, input.LlmKind, "llmUrl");
            if (!url.IsSuccess)
            {
                return url.Error;
            }

            llm = new AiEndpoint(input.LlmKind, url.Value, input.LlmModel!.Trim());
        }

        AiEndpoint? typeOne = null;
        if (!Blank(input.TypeOneUrl))
        {
            Result<Uri?> url = ServiceUrl(input.TypeOneUrl, AiProviderKind.TypeSafe, "typeOneUrl");
            if (!url.IsSuccess)
            {
                return url.Error;
            }

            // laya-mlx serves one model and answers without being told which.
            typeOne = new AiEndpoint(AiProviderKind.TypeSafe, url.Value, string.Empty);
        }

        if (input.Mail == MailClassifier.Llm && llm is null)
        {
            return Error.Validation("Mail is set to use the LLM: set up the LLM below, or choose another option.", "mail");
        }

        if (input.Mail == MailClassifier.TypeOne && typeOne is null)
        {
            return Error.Validation("Mail is set to use the Type 1 model: enter its URL below, or choose another option.", "mail");
        }

        foreach ((double? reject, string target) in new[] { (input.LlmRejectAbove, "llmRejectAbove"), (input.TypeOneRejectAbove, "typeOneRejectAbove") })
        {
            if (reject is { } r && (double.IsNaN(r) || r < 0.5 || r > 1))
            {
                return Error.Validation("The refusal threshold is a confidence between 0.5 and 1, or empty to never refuse.", target);
            }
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

        bool transcriptionOn = input.TranscriptionOn ?? transcription is not null;
        if (transcriptionOn && transcription is null)
        {
            return Error.Validation("Call transcription is on: set up the transcription server below, or turn it off.", "transcriptionOn");
        }

        if (input.SummariesOn)
        {
            if (llm is null)
            {
                return Error.Validation("Call summaries use the LLM: set it up below.", "summariesOn");
            }

            if (!llm.Kind.ServesNextcloud())
            {
                return Error.Validation($"Nextcloud summarises with an OpenAI-compatible chat model; {llm.Kind.Name()} cannot be used for summaries.", "summariesOn");
            }

            if (!transcriptionOn)
            {
                return Error.Validation("Talk summarises a recording's transcript: turn call transcription on to turn summaries on.", "summariesOn");
            }
        }

        return new Validated(llm, typeOne, transcription, transcriptionOn);
    }

    private static Result<Uri?> ServiceUrl(string? text, AiProviderKind kind, string target)
    {
        if (Blank(text))
        {
            return kind.NeedsUrl()
                ? Error.Validation($"Enter the {kind.Name()} server's base URL, as the mail server and Nextcloud containers reach it.", target)
                : Result<Uri?>.Success(null);
        }

        return TryHttpUrl(text!, out Uri? url)
            ? Result<Uri?>.Success(url)
            : Error.Validation("Enter the service's base URL as http(s)://host[:port][/path].", target);
    }

    private static bool TryHttpUrl(string text, out Uri? url) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out url) && url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment);

    private static bool SameUrl(Uri? a, Uri? b) =>
        string.Equals(a?.AbsoluteUri.TrimEnd('/'), b?.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    internal sealed record Validated(AiEndpoint? Llm, AiEndpoint? TypeOne, AiTranscription? Transcription, bool TranscriptionOn);
}
