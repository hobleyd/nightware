using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.Extensions.Logging;

using Nightware.Adapters.Jmap.Core.Errors;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>
/// Stalwart's side of the AI page (ADR 0010 D2–D4). Native mode is the <c>x:AiModel</c> named <see cref="ModelName"/>
/// as the one tier of the <c>x:SpamAi</c> singleton (Enterprise objects: stored without a licence, but only run with one).
/// Hook mode is an <c>x:MtaHook</c> carrying <see cref="SpamHookConfig.HeaderName"/>; <c>x:MtaHook</c> has no name, so
/// that header is how the console knows its own hook. Every change is followed by <c>ReloadSettings</c>.
/// </summary>
internal sealed partial class StalwartMailAi(IStalwartManagementClient client, ILogger<StalwartMailAi> logger) : IMailAi
{
    /// <summary>The name of the console's model.</summary>
    internal const string ModelName = "nightware";

    private const string Singleton = "singleton";

    /// <summary>How long Stalwart waits for the hook; the hook answers before, accepting unchanged, when the model is slow.</summary>
    internal const int HookTimeoutMs = 20000;

    public async Task<Result<MailAiState>> GetAsync(CancellationToken cancellationToken)
    {
        Result<Snapshot> read = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        Snapshot s = read.Value;
        bool native = s.Model is not null && s.SpamAi is { } ai && Type(ai) == "Enable" && TierModelIds(ai).Contains(Id(s.Model));
        MailAiMode mode = native ? MailAiMode.Native : s.Hooks.Count > 0 && IsSwitchedOn(s.Hooks[0]) ? MailAiMode.Hook : MailAiMode.Off;
        return new MailAiState(s.Licensed, mode)
        {
            NativeEndpoint = s.Model is null ? null : Endpoint(s.Model),
            NativeHasApiKey = s.Model?["apiKey"] is JsonObject key && Type(key) is not (null or "None"),
            Scoring = s.SpamAi?["mode"]?.GetValue<string>() == "Shadow" ? MailAiScoring.Shadow : MailAiScoring.Automatic,
            SealedHookConfig = s.Hooks.Count > 0 ? HookConfig(s.Hooks[0]) : null,
        };
    }

    public async Task<Result> UseNativeAsync(NativeMailAi settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Result<Snapshot> read = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        Snapshot s = read.Value;
        string type = ModelType(settings.Endpoint.Kind);
        JsonObject model = ModelObject(settings);

        // A model's variant cannot change in place: another kind is a new model (and the old one goes, after the tier moves).
        string? keep = s.Model is not null && Type(s.Model) == type ? Id(s.Model) : null;
        var write = new JmapRequestBuilder();
        string modelId;
        if (keep is not null)
        {
            var update = write.Add(StalwartMethods.AiModelSet, new StalwartSetRequest { Update = new Dictionary<string, JsonObject> { [keep] = model } });
            Result<JmapResponse> sent = await client.SendAsync(write, cancellationToken).ConfigureAwait(false);
            Result updated = sent.Bind(r => r.Get(update)).Match(r => r.Updated(keep), static e => Result.Failure(e));
            if (!updated.IsSuccess)
            {
                return updated;
            }

            modelId = keep;
        }
        else
        {
            model["@type"] = type;
            model["name"] = ModelName;
            var create = write.Add(StalwartMethods.AiModelSet, new StalwartSetRequest { Create = new Dictionary<string, JsonObject> { ["m"] = model } });
            Result<JmapResponse> sent = await client.SendAsync(write, cancellationToken).ConfigureAwait(false);
            Result<StalwartCreated> created = sent.Bind(r => r.Get(create)).Bind(r => r.Created("m"));
            if (!created.IsSuccess)
            {
                return created.Error;
            }

            modelId = created.Value.Id;
        }

        var spamAi = new JsonObject
        {
            ["@type"] = "Enable",
            ["mode"] = settings.Scoring == MailAiScoring.Shadow ? "Shadow" : "Automatic",
            ["tiers"] = new JsonObject { ["0"] = new JsonObject { ["modelId"] = modelId } },
        };
        var request = new JmapRequestBuilder();
        var enable = request.Add(StalwartMethods.SpamAiSet, new StalwartSetRequest { Update = new Dictionary<string, JsonObject> { [Singleton] = spamAi } });
        var cleanModels = s.Models.All(m => Id(m) == modelId) ? null : request.Add(StalwartMethods.AiModelSet, new StalwartSetRequest { Destroy = [.. s.Models.Select(Id).Where(id => id != modelId)] });
        var reload = request.Add(StalwartMethods.ActionSet, StalwartMailDomains.ReloadSettings());
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        Result enabled = response.Value.Get(enable).Match(static r => r.Updated(Singleton), static e => Result.Failure(e));
        if (!enabled.IsSuccess)
        {
            return enabled;
        }

        LogNative(logger, settings.Endpoint.Kind, settings.Endpoint.Model);
        return Finish(response.Value, reload, cleanModels, null);
    }

    public async Task<Result> UseHookAsync(MailAiHook hook, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Result<Snapshot> read = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        Result<string> enable = hook.Enabled ? EnableExpression(hook.SkipNetworks) : Off;
        if (!enable.IsSuccess)
        {
            return enable.Error;
        }

        Snapshot s = read.Value;
        var body = new JsonObject
        {
            ["url"] = hook.Url.AbsoluteUri,
            ["enable"] = new JsonObject { ["else"] = enable.Value },
            ["stages"] = new JsonObject { ["data"] = true },
            ["tempFailOnError"] = false,
            ["timeout"] = HookTimeoutMs,
            ["httpHeaders"] = new JsonObject { [SpamHookConfig.HeaderName] = hook.SealedConfig },
        };

        var request = new JmapRequestBuilder();
        string? keep = s.Hooks.Count > 0 ? Id(s.Hooks[0]) : null;
        var write = request.Add(StalwartMethods.MtaHookSet, keep is null
            ? new StalwartSetRequest { Create = new Dictionary<string, JsonObject> { ["h"] = body } }
            : new StalwartSetRequest { Update = new Dictionary<string, JsonObject> { [keep] = body } });
        // Switched off, the hook only holds the services: Stalwart's own stage (if it is what mail uses) stays.
        var disable = hook.Enabled ? request.Add(StalwartMethods.SpamAiSet, DisableSpamAi()) : null;
        var cleanModels = !hook.Enabled || s.Models.Count == 0 ? null : request.Add(StalwartMethods.AiModelSet, new StalwartSetRequest { Destroy = [.. s.Models.Select(Id)] });
        var cleanHooks = s.Hooks.Count <= 1 ? null : request.Add(StalwartMethods.MtaHookSet, new StalwartSetRequest { Destroy = [.. s.Hooks.Skip(1).Select(Id)] });
        var reload = request.Add(StalwartMethods.ActionSet, StalwartMailDomains.ReloadSettings());
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        Result written = keep is null
            ? response.Value.Get(write).Bind(static r => r.Created("h")).ToResult()
            : response.Value.Get(write).Match(r => r.Updated(keep), static e => Result.Failure(e));
        if (!written.IsSuccess)
        {
            return written;
        }

        if (disable is not null && response.Value.Get(disable).Match(static r => r.Updated(Singleton), static e => Result.Failure(e)) is { IsSuccess: false } disabled)
        {
            return disabled;
        }

        LogHook(logger, hook.Url, hook.Enabled);
        return Finish(response.Value, reload, cleanModels, cleanHooks);
    }

    public async Task<Result> TurnOffAsync(CancellationToken cancellationToken)
    {
        Result<Snapshot> read = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            return read.Error;
        }

        Snapshot s = read.Value;
        var request = new JmapRequestBuilder();
        var disable = request.Add(StalwartMethods.SpamAiSet, DisableSpamAi());
        var cleanModels = s.Models.Count == 0 ? null : request.Add(StalwartMethods.AiModelSet, new StalwartSetRequest { Destroy = [.. s.Models.Select(Id)] });
        var cleanHooks = s.Hooks.Count == 0 ? null : request.Add(StalwartMethods.MtaHookSet, new StalwartSetRequest { Destroy = [.. s.Hooks.Select(Id)] });
        var reload = request.Add(StalwartMethods.ActionSet, StalwartMailDomains.ReloadSettings());
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        Result disabled = response.Value.Get(disable).Match(static r => r.Updated(Singleton), static e => Result.Failure(e));
        if (!disabled.IsSuccess)
        {
            return disabled;
        }

        LogOff(logger);
        return Finish(response.Value, reload, cleanModels, cleanHooks);
    }

    public async Task<Result<MailAiProbe>> ProbeAsync(CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var run = request.Add(StalwartMethods.ActionRun, new StalwartSetRequest
        {
            Create = new Dictionary<string, JsonObject>
            {
                ["t"] = new JsonObject
                {
                    ["@type"] = "ClassifySpam",
                    ["message"] = ProbeMessage,
                    ["remoteIp"] = "203.0.113.7",
                    ["ehloDomain"] = "mx.paypa1-verify.example",
                    ["mailFrom"] = "security@paypa1-verify.example",
                    ["rcptTo"] = new JsonObject { ["probe@nightware.invalid"] = true },
                },
            },
        });
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Result<JsonObject> created = response.Bind(r => r.Get(run)).Bind(static r => r.Created("t"));
        if (!created.IsSuccess)
        {
            return created.Error;
        }

        string? gate = Text(created.Value["aiGate"]);
        return new MailAiProbe(string.Equals(gate, "run", StringComparison.OrdinalIgnoreCase), gate, Text(created.Value["aiVerdict"]));
    }

    /// <summary>A plain phishing sample (<c>.example</c> domains, documentation address) for <see cref="ProbeAsync"/>.</summary>
    internal const string ProbeMessage =
        "From: \"PayPal Security\" <security@paypa1-verify.example>\r\n" +
        "To: probe@nightware.invalid\r\n" +
        "Subject: Urgent: your account has been limited\r\n" +
        "Date: Mon, 07 Dec 2026 10:00:00 +0000\r\n" +
        "Message-ID: <probe@paypa1-verify.example>\r\n" +
        "MIME-Version: 1.0\r\n" +
        "Content-Type: text/plain; charset=utf-8\r\n\r\n" +
        "We detected unusual activity and limited your PayPal account.\r\n" +
        "Confirm your password and card details within 24 hours at http://paypa1-verify.example/login\r\n";

    /// <summary>
    /// The hook's <c>enable</c> expression: unauthenticated mail from outside <paramref name="networks"/>. Each network is
    /// checked to be a plain CIDR, since it is written into an expression.
    /// </summary>
    internal static Result<string> EnableExpression(IReadOnlyList<string> networks)
    {
        var parts = new List<string> { "is_empty(authenticated_as)" };
        foreach (string network in networks.Select(static n => n.Trim()).Where(static n => n.Length > 0))
        {
            if (!CidrPattern().IsMatch(network))
            {
                return Error.Validation($"'{network}' is not a network in CIDR form (Ai:SkipNetworks).");
            }

            parts.Add($"!is_ip_in_cidr(remote_ip, '{network}')");
        }

        return string.Join(" && ", parts);
    }

    internal static string ModelType(AiProviderKind kind) => kind switch
    {
        AiProviderKind.Ollama => "Ollama",
        AiProviderKind.OpenAiCompatible => "OpenAi",
        AiProviderKind.Anthropic => "Anthropic",
        AiProviderKind.Gemini => "Gemini",
        AiProviderKind.TypeSafe => "TypeSafe",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The model's settings (not its type or name). A null key is left out, so Stalwart keeps the one it has.</summary>
    internal static JsonObject ModelObject(NativeMailAi settings)
    {
        AiEndpoint endpoint = settings.Endpoint;
        var model = new JsonObject
        {
            ["model"] = endpoint.Model,
            ["url"] = endpoint.Url?.AbsoluteUri.TrimEnd('/'),
        };
        if (endpoint.Kind == AiProviderKind.OpenAiCompatible)
        {
            model["profile"] = string.Equals(endpoint.Url?.Host, "api.openai.com", StringComparison.OrdinalIgnoreCase) ? "OpenAi" : "Generic";
        }

        if (settings.ApiKey is { } key)
        {
            model["apiKey"] = key.Length == 0
                ? new JsonObject { ["@type"] = "None" }
                : new JsonObject { ["@type"] = "Value", ["secret"] = key };
        }

        return model;
    }

    private static StalwartSetRequest DisableSpamAi() =>
        new() { Update = new Dictionary<string, JsonObject> { [Singleton] = new JsonObject { ["@type"] = "Disable" } } };

    private Result Finish(
        JmapResponse response,
        JmapCall<SetResponse<StalwartCreated>> reload,
        JmapCall<SetResponse<StalwartCreated>>? cleanModels,
        JmapCall<SetResponse<StalwartCreated>>? cleanHooks)
    {
        foreach (var clean in new[] { cleanModels, cleanHooks })
        {
            if (clean is not null && response.Get(clean).Match(static r => r.AllSucceeded(), static e => Result.Failure(e)) is { IsSuccess: false } left)
            {
                // The change itself is in; a leftover object is harmless and the next apply removes it.
                LogCleanupFailed(logger, left.Error.Kind);
            }
        }

        Result reloaded = response.Get(reload).Bind(static r => r.Created("r")).ToResult();
        if (!reloaded.IsSuccess)
        {
            LogReloadFailed(logger, reloaded.Error.Kind);
            return Error.BackendUnavailable("The mail server saved the AI settings but did not reload them; they apply at its next reload or restart.");
        }

        return Result.Success();
    }

    private async Task<Result<Snapshot>> ReadAsync(CancellationToken cancellationToken)
    {
        var request = new JmapRequestBuilder();
        var enterprise = request.Add(StalwartMethods.EnterpriseGet, new StalwartGetRequest { Ids = [Singleton], Properties = ["licenseKey"] });
        var spamAi = request.Add(StalwartMethods.SpamAiGet, new StalwartGetRequest { Ids = [Singleton] });
        var models = request.Add(StalwartMethods.AiModelGet, new StalwartGetRequest());
        var hooks = request.Add(StalwartMethods.MtaHookGet, new StalwartGetRequest());
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error;
        }

        Result<GetResponse<JsonObject>> licence = response.Value.Get(enterprise);
        Result<GetResponse<JsonObject>> ai = response.Value.Get(spamAi);
        Result<GetResponse<JsonObject>> modelList = response.Value.Get(models);
        Result<GetResponse<JsonObject>> hookList = response.Value.Get(hooks);
        foreach (var part in new[] { licence, ai, modelList, hookList })
        {
            if (!part.IsSuccess)
            {
                return part.Error;
            }
        }

        // Without a licence key the value is the variant "None"; an Enterprise server has one of the other variants.
        bool licensed = licence.Value.List is [var e, ..] && e["licenseKey"] is JsonObject key && Type(key) is { } t && t != "None";
        List<JsonObject> ours = [.. modelList.Value.List.Where(static m => Text(m["name"]) == ModelName)];
        List<JsonObject> ourHooks = [.. hookList.Value.List.Where(static h => HookConfig(h) is not null)];
        return new Snapshot(licensed, ai.Value.List is [var singleton, ..] ? singleton : null, ours.FirstOrDefault(), ours, ourHooks);
    }

    private static AiEndpoint? Endpoint(JsonObject model)
    {
        AiProviderKind? kind = Type(model) switch
        {
            "Ollama" => AiProviderKind.Ollama,
            "OpenAi" => AiProviderKind.OpenAiCompatible,
            "Anthropic" => AiProviderKind.Anthropic,
            "Gemini" => AiProviderKind.Gemini,
            "TypeSafe" => AiProviderKind.TypeSafe,
            _ => null,
        };
        string? url = Text(model["url"]);
        return kind is null
            ? null
            : new AiEndpoint(kind.Value, url is not null && Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ? parsed : null, Text(model["model"]) ?? string.Empty);
    }

    /// <summary>The model ids the tiers reference, whether Stalwart sends an index-keyed map or an array.</summary>
    private static List<string> TierModelIds(JsonObject spamAi)
    {
        IEnumerable<JsonNode?> tiers = spamAi["tiers"] switch
        {
            JsonObject map => map.Select(static p => p.Value),
            JsonArray array => array,
            _ => [],
        };
        return [.. tiers.OfType<JsonObject>().Select(static t => Text(t["modelId"])).OfType<string>()];
    }

    /// <summary>The <c>enable</c> expression of a hook kept only to hold the services: never true.</summary>
    internal const string Off = "false";

    /// <summary>Whether Stalwart calls the hook: its <c>enable</c> expression is anything but the constant <c>false</c>.</summary>
    internal static bool IsSwitchedOn(JsonObject hook) =>
        !(hook["enable"] is JsonObject enable && Text(enable["else"]) is { } expression && expression.Trim() == Off
          && (enable["match"] is not JsonObject match || match.Count == 0));

    private static string? HookConfig(JsonObject hook) =>
        hook["httpHeaders"] is JsonObject headers
            ? headers.FirstOrDefault(static h => string.Equals(h.Key, SpamHookConfig.HeaderName, StringComparison.OrdinalIgnoreCase)).Value is JsonValue v && v.TryGetValue(out string? text) ? text : null
            : null;

    private static string Id(JsonObject node) => Text(node["id"]) ?? string.Empty;

    private static string? Type(JsonObject node) => Text(node["@type"]);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    [GeneratedRegex(@"^[0-9A-Fa-f:.]+/\d{1,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CidrPattern();

    private sealed record Snapshot(bool Licensed, JsonObject? SpamAi, JsonObject? Model, IReadOnlyList<JsonObject> Models, IReadOnlyList<JsonObject> Hooks);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stalwart's AI spam stage now uses the {Kind} model {Model}")]
    private static partial void LogNative(ILogger logger, AiProviderKind kind, string model);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stalwart's spam hook at {Url} written, switched on: {On}")]
    private static partial void LogHook(ILogger logger, Uri url, bool on);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stalwart's AI classification turned off")]
    private static partial void LogOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stalwart kept an old AI model or hook ({Kind}); the next apply removes it")]
    private static partial void LogCleanupFailed(ILogger logger, ErrorKind kind);

    [LoggerMessage(Level = LogLevel.Error, Message = "Stalwart saved the AI settings but ReloadSettings failed ({Kind})")]
    private static partial void LogReloadFailed(ILogger logger, ErrorKind kind);
}
