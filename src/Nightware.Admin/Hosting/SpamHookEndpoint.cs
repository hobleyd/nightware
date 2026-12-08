using System.Text.Json;
using System.Text.Json.Nodes;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Hosting;

/// <summary>
/// <c>POST /internal/spam-hook</c>: Stalwart's MTA hook at DATA (ADR 0010 D3). Anonymous: the request is trusted only as
/// far as its <see cref="SpamHookConfig.HeaderName"/> opens with the console's key ring, and Caddy never routes
/// <c>/console/internal/*</c>, so only the stack's own network reaches it. Every failure answers <c>accept</c> with no
/// change: a slow or broken AI service never delays or loses mail.
/// </summary>
public static partial class SpamHookEndpoint
{
    public const string Path = "/internal/spam-hook";

    private static readonly JsonObject Accept = new() { ["action"] = "accept" };

    public static IEndpointRouteBuilder MapSpamHook(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapPost(Path, HandleAsync).AllowAnonymous().DisableAntiforgery();
        return endpoints;
    }

    internal static async Task<IResult> HandleAsync(HttpContext context, ClassifyInboundMessage classify, ILoggerFactory loggers)
    {
        ILogger logger = loggers.CreateLogger(typeof(SpamHookEndpoint).FullName!);
        InboundMessage? message;
        try
        {
            message = Read(await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            message = null;
        }

        if (message is null)
        {
            LogUnreadable(logger);
            return Results.Json(Accept);
        }

        int forged = Forged(message);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(ClassifyInboundMessage.Deadline);
        string? sealedConfig = context.Request.Headers[SpamHookConfig.HeaderName];
        (SpamHookDecision decision, Error? failure) = await classify.ExecuteAsync(sealedConfig, message, deadline.Token).ConfigureAwait(false);
        if (failure is not null)
        {
            LogFailed(logger, failure.Kind, failure.Message);
            return Results.Json(Answer(SpamHookDecision.Unchanged, forged));
        }

        LogDecided(logger, decision.Header ?? "none", decision.Reject);
        return Results.Json(Answer(decision, forged));
    }

    /// <summary>How many <see cref="SpamHookDecision.HeaderName"/> headers the message arrived with: a sender's forgeries.</summary>
    internal static int Forged(InboundMessage message) =>
        message.Headers.Count(static h => string.Equals(h.Key.Trim(), SpamHookDecision.HeaderName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The answer to Stalwart. Stalwart appends an added header after the message's own, so a verdict header the sender
    /// wrote would sit beside ours; each one is deleted first (<c>changeHeader</c> with an empty value, last first so the
    /// indexes hold; verified on Stalwart 1.1.0), even when nothing is decided, so the stored message carries at most the
    /// hook's own.
    /// </summary>
    internal static JsonObject Answer(SpamHookDecision decision, int forged = 0)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Reject)
        {
            return new JsonObject
            {
                ["action"] = "reject",
                ["response"] = new JsonObject { ["status"] = 550, ["enhanced_status"] = "5.7.1", ["message"] = SpamHookDecision.RejectMessage },
            };
        }

        var modifications = new JsonArray();
        for (int index = forged; index >= 1; index--)
        {
            modifications.Add(new JsonObject { ["type"] = "changeHeader", ["index"] = index, ["name"] = SpamHookDecision.HeaderName, ["value"] = string.Empty });
        }

        if (decision.Header is not null)
        {
            modifications.Add(new JsonObject { ["type"] = "addHeader", ["name"] = SpamHookDecision.HeaderName, ["value"] = decision.Header });
        }

        return modifications.Count == 0
            ? new JsonObject { ["action"] = "accept" }
            : new JsonObject { ["action"] = "accept", ["modifications"] = modifications };
    }

    /// <summary>The DATA-stage request: <c>context.client.ip</c> and <c>helo</c>, <c>envelope.from/to</c>, <c>message.headers</c> (name, raw value) and <c>contents</c>.</summary>
    internal static InboundMessage? Read(JsonNode? root)
    {
        if (root?["message"] is not JsonObject message)
        {
            return null;
        }

        var headers = new List<KeyValuePair<string, string>>();
        if (message["headers"] is JsonArray list)
        {
            foreach (JsonArray pair in list.OfType<JsonArray>().Where(static p => p.Count == 2))
            {
                if (Text(pair[0]) is { } name && Text(pair[1]) is { } value)
                {
                    headers.Add(KeyValuePair.Create(name, value));
                }
            }
        }

        List<string> recipients = root["envelope"]?["to"] is JsonArray to
            ? [.. to.Select(static r => Text(r?["address"])).OfType<string>()]
            : [];
        return new InboundMessage(Text(root["context"]?["client"]?["ip"]), Text(root["envelope"]?["from"]?["address"]), recipients, headers, Text(message["contents"]) ?? string.Empty)
        {
            Helo = Text(root["context"]?["client"]?["helo"]),
        };
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Spam hook verdict {Verdict}, refused: {Rejected}")]
    private static partial void LogDecided(ILogger logger, string verdict, bool rejected);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Spam hook accepted a message unclassified ({Kind}): {Reason}")]
    private static partial void LogFailed(ILogger logger, ErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Spam hook got a request it could not read; the message is accepted unchanged")]
    private static partial void LogUnreadable(ILogger logger);
}
