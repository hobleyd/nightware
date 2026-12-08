using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Nightware.Adapters.Jmap.Core.Errors;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>
/// <see cref="ISenderAuthenticator"/> through Stalwart's own checks: the <c>TroubleshootDmarc</c> action runs SPF, DKIM and
/// DMARC for a message, client address, HELO name and envelope exactly as Stalwart does at SMTP, without the rest of the
/// spam pipeline. The hook needs it because Stalwart leaves its <c>Authentication-Results</c> out of what the hook gets.
/// </summary>
internal sealed class StalwartSenderAuthenticator(IStalwartManagementClient client) : ISenderAuthenticator
{
    public async Task<Result<SenderAuthentication>> CheckAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Request(message) is not { } action)
        {
            return Error.Validation("The message has no client address or sender to check.", "message");
        }

        var request = new JmapRequestBuilder();
        var run = request.Add(StalwartMethods.ActionRun, new StalwartSetRequest
        {
            Create = new Dictionary<string, JsonObject> { ["a"] = action },
        });
        Result<JmapResponse> response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.Bind(r => r.Get(run)).Bind(static r => r.Created("a")).Map(Read);
    }

    /// <summary>The <c>TroubleshootDmarc</c> action for <paramref name="message"/>; null without a client address.</summary>
    internal static JsonObject? Request(InboundMessage message)
    {
        if (message.ClientIp is not { } ip || !IPAddress.TryParse(ip, out _))
        {
            return null;
        }

        string mailFrom = message.MailFrom ?? string.Empty;
        string helo = string.IsNullOrWhiteSpace(message.Helo) ? ip : message.Helo;
        int at = mailFrom.LastIndexOf('@');
        var action = new JsonObject
        {
            ["@type"] = "TroubleshootDmarc",
            ["remoteIp"] = ip,
            ["ehloDomain"] = helo,
            ["mailFrom"] = mailFrom,
            ["spfEhloDomain"] = helo,
            ["spfMailFromDomain"] = at >= 0 ? mailFrom[(at + 1)..] : helo,
            ["message"] = Raw(message),
            ["rcptTo"] = new JsonObject([.. message.Recipients.Distinct(StringComparer.OrdinalIgnoreCase).Select(static r => KeyValuePair.Create(r, (JsonNode?)true))]),
        };
        return action;
    }

    /// <summary>The message as received: each header with its raw value (leading space and CRLF), a blank line, the body.</summary>
    internal static string Raw(InboundMessage message)
    {
        var raw = new StringBuilder();
        foreach ((string name, string value) in message.Headers)
        {
            raw.Append(name).Append(':').Append(value);
            if (!value.EndsWith('\n'))
            {
                raw.Append("\r\n");
            }
        }

        return raw.Append("\r\n").Append(message.Contents).ToString();
    }

    /// <summary>The action's results as <c>Authentication-Results</c> words. DKIM passes when any signature does; otherwise the first signature's result.</summary>
    internal static SenderAuthentication Read(JsonObject result)
    {
        ArgumentNullException.ThrowIfNull(result);
        string dkim = result["dkimPass"] is JsonValue pass && pass.TryGetValue(out bool passed) && passed
            ? SenderAuthentication.Pass
            : Word(First(result["dkimResults"]));
        string dmarc = result["dmarcPass"] is JsonValue dmarcPass && dmarcPass.TryGetValue(out bool dmarcPassed) && dmarcPassed
            ? SenderAuthentication.Pass
            : Word(result["dmarcResult"]);
        return new SenderAuthentication(Word(result["spfMailFromResult"]), dkim, dmarc);
    }

    /// <summary>The first entry of an object list, which Stalwart v1.1.0 sends as a map keyed by position (<c>{"0": …}</c>).</summary>
    private static JsonNode? First(JsonNode? list) => list switch
    {
        JsonObject map => map.Select(static e => e.Value).FirstOrDefault(),
        JsonArray array => array.FirstOrDefault(),
        _ => null,
    };

    /// <summary>An <c>x:DmarcTroubleshootAuthResult</c> (<c>Pass</c>, <c>Fail</c>, <c>SoftFail</c>, …) in lower case; none when absent.</summary>
    private static string Word(JsonNode? node) =>
        node?["@type"] is JsonValue type && type.TryGetValue(out string? name) && !string.IsNullOrEmpty(name)
            ? name.ToLowerInvariant()
            : "none";
}
