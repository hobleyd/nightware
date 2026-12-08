using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Dav.Administration;

/// <summary>
/// Nextcloud's recording transcripts and summaries (ADR 0010 D1): integration_openai's admin settings, written through
/// the app's own routes (<c>PUT /apps/integration_openai/admin-config[/sensitive]</c>, which store keys encrypted the way
/// the app reads them back; Basic auth passes the sensitive route's password confirmation), read back through
/// <c>provisioning_api</c>'s app config, and Talk's <c>call_recording_transcription</c>/<c>_summary</c>. The app is
/// enabled and disabled over OCS; <c>configure.sh</c> installs it. Keys read back only as "set" or not.
/// </summary>
internal sealed partial class NextcloudGroupwareAi(NextcloudProvisioningClient client, ILogger<NextcloudGroupwareAi> logger) : IGroupwareAi
{
    internal const string App = "integration_openai";

    /// <summary>How long Nextcloud waits for a transcription or summary (seconds); a recording can be long.</summary>
    internal const int RequestTimeoutSeconds = 900;

    private const string AppPath = "ocs/v1.php/cloud/apps/" + App;
    private const string ConfigPath = "ocs/v2.php/apps/provisioning_api/api/v1/config/apps/";

    public async Task<Result<GroupwareAiState>> GetAsync(CancellationToken cancellationToken)
    {
        Task<Result<bool>> enabled = EnabledAsync(cancellationToken);
        string[] keys = ["url", "default_completion_model_id", "llm_provider_enabled", "api_key", "stt_url", "default_stt_model_id", "stt_api_key"];
        Task<Result<string>>[] openAi = [.. keys.Select(k => ReadAsync(App, k, cancellationToken))];
        Task<Result<string>> transcripts = ReadAsync("spreed", "call_recording_transcription", cancellationToken);
        Task<Result<string>> summaries = ReadAsync("spreed", "call_recording_summary", cancellationToken);
        await Task.WhenAll([enabled, .. openAi, transcripts, summaries]).ConfigureAwait(false);

        if (!enabled.Result.IsSuccess)
        {
            return enabled.Result.Error;
        }

        foreach (Task<Result<string>> read in openAi.Append(transcripts).Append(summaries))
        {
            if (!read.Result.IsSuccess)
            {
                return read.Result.Error;
            }
        }

        string url = openAi[0].Result.Value;
        string summaryModel = openAi[1].Result.Value;
        bool llm = openAi[2].Result.Value is "1" or "true";
        string sttUrl = openAi[4].Result.Value;
        string sttModel = openAi[5].Result.Value;
        bool on = enabled.Result.Value;

        // An empty stt_url means transcription uses the main URL (configure.sh's NEXTCLOUD_AI_URL alone).
        Uri? service = Absolute(url);
        Uri? transcription = Absolute(sttUrl) ?? service;
        return new GroupwareAiState(on)
        {
            ServiceUrl = service,
            SummaryModel = llm && summaryModel.Length > 0 ? summaryModel : null,
            HasApiKey = openAi[3].Result.Value.Length > 0,
            Transcription = transcription is not null && sttModel.Length > 0 ? new AiTranscription(transcription, sttModel) : null,
            HasTranscriptionApiKey = Absolute(sttUrl) is null ? openAi[3].Result.Value.Length > 0 : openAi[6].Result.Value.Length > 0,
            TranscriptsOn = on && transcripts.Result.Value == "yes",
            SummariesOn = on && llm && summaries.Result.Value == "yes",
        };
    }

    public async Task<Result> ApplyAsync(GroupwareAiChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        Result enabled = await SetEnabledAsync(true, cancellationToken).ConfigureAwait(false);
        if (!enabled.IsSuccess)
        {
            return enabled;
        }

        var sensitive = new JsonObject
        {
            ["url"] = change.ServiceUrl.AbsoluteUri.TrimEnd('/'),
            ["stt_url"] = change.Transcription.Url.AbsoluteUri.TrimEnd('/'),
        };
        if (change.ApiKey is not null)
        {
            sensitive["api_key"] = change.ApiKey;
        }

        if (change.TranscriptionApiKey is not null)
        {
            sensitive["stt_api_key"] = change.TranscriptionApiKey;
        }

        bool summaries = change.SummaryModel is not null;
        var settings = new JsonObject
        {
            ["service_name"] = string.Empty,
            ["stt_service_name"] = string.Empty,
            ["default_stt_model_id"] = change.Transcription.Model,
            ["request_timeout"] = RequestTimeoutSeconds,
            ["stt_request_timeout"] = RequestTimeoutSeconds,
            ["stt_provider_enabled"] = true,
            ["llm_provider_enabled"] = summaries,
            ["t2i_provider_enabled"] = false,
            ["tts_provider_enabled"] = false,
            ["translation_provider_enabled"] = false,
        };
        if (summaries)
        {
            settings["default_completion_model_id"] = change.SummaryModel;
        }

        foreach ((string path, JsonObject values) in new[] { ("index.php/apps/" + App + "/admin-config/sensitive", sensitive), ("index.php/apps/" + App + "/admin-config", settings) })
        {
            Result<int> sent = await client.SendAppAsync(HttpMethod.Put, path, new JsonObject { ["values"] = values }, cancellationToken).ConfigureAwait(false);
            if (!sent.IsSuccess)
            {
                return sent.Error;
            }

            if (sent.Value is not (>= 200 and < 300))
            {
                return Error.BackendUnavailable($"Nextcloud refused integration_openai's settings (HTTP {sent.Value}).");
            }
        }

        Result talk = await TalkAsync(transcripts: true, summaries, cancellationToken).ConfigureAwait(false);
        if (talk.IsSuccess)
        {
            LogApplied(logger, change.Transcription.Model, change.SummaryModel);
        }

        return talk;
    }

    public async Task<Result> TurnOffAsync(CancellationToken cancellationToken)
    {
        Result talk = await TalkAsync(transcripts: false, summaries: false, cancellationToken).ConfigureAwait(false);
        if (!talk.IsSuccess)
        {
            return talk;
        }

        Result<bool> enabled = await EnabledAsync(cancellationToken).ConfigureAwait(false);
        if (!enabled.IsSuccess)
        {
            return enabled.Error;
        }

        Result off = enabled.Value ? await SetEnabledAsync(false, cancellationToken).ConfigureAwait(false) : Result.Success();
        if (off.IsSuccess)
        {
            LogOff(logger);
        }

        return off;
    }

    private async Task<Result> TalkAsync(bool transcripts, bool summaries, CancellationToken cancellationToken)
    {
        foreach ((string key, bool value) in new[] { ("call_recording_transcription", transcripts), ("call_recording_summary", summaries) })
        {
            Result<OcsReply> sent = await client.SendAsync(HttpMethod.Post, ConfigPath + "spreed/" + key, new JsonObject { ["value"] = value ? "yes" : "no" }, cancellationToken).ConfigureAwait(false);
            if (!sent.IsSuccess)
            {
                return sent.Error;
            }

            if (!sent.Value.Succeeded)
            {
                return sent.Value.ToError("Nextcloud has no Talk app.");
            }
        }

        return Result.Success();
    }

    private async Task<Result<bool>> EnabledAsync(CancellationToken cancellationToken)
    {
        Result<OcsReply> sent = await client.SendAsync(HttpMethod.Get, "ocs/v1.php/cloud/apps?filter=enabled", null, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            return sent.Error;
        }

        return sent.Value.Succeeded
            ? sent.Value.Data?["apps"] is JsonArray apps && apps.Any(static a => a is JsonValue v && v.TryGetValue(out string? id) && id == App)
            : sent.Value.ToError("Nextcloud has no app list.");
    }

    private async Task<Result> SetEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        Result<OcsReply> sent = await client.SendAsync(enabled ? HttpMethod.Post : HttpMethod.Delete, AppPath, null, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            return sent.Error;
        }

        return sent.Value.Succeeded
            ? Result.Success()
            : enabled
                ? Error.BackendUnavailable("Nextcloud could not enable integration_openai; it is installed by deploy/nextcloud/configure.sh.")
                : sent.Value.ToError("Nextcloud has no integration_openai app.");
    }

    /// <summary>An app config value; empty when the key is not set.</summary>
    private async Task<Result<string>> ReadAsync(string app, string key, CancellationToken cancellationToken)
    {
        Result<OcsReply> sent = await client.SendAsync(HttpMethod.Get, ConfigPath + app + "/" + key, null, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            return sent.Error;
        }

        if (sent.Value.IsOcsNotFound)
        {
            return string.Empty;
        }

        return sent.Value.Succeeded
            ? sent.Value.Data?["data"] is JsonValue value && value.TryGetValue(out string? text) ? text : string.Empty
            : sent.Value.ToError("Nextcloud has no app config.");
    }

    private static Uri? Absolute(string text) =>
        text.Length > 0 && Uri.TryCreate(text, UriKind.Absolute, out Uri? url) ? url : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Nextcloud recording transcripts use {Model}; summaries use {Summary}")]
    private static partial void LogApplied(ILogger logger, string model, string? summary);

    [LoggerMessage(Level = LogLevel.Information, Message = "Nextcloud recording transcripts and summaries turned off")]
    private static partial void LogOff(ILogger logger);
}
