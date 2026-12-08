using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using MimeKit;

using Nightware.Application.Administration.Ai;

namespace Nightware.Adapters.Ai;

/// <summary>
/// The record of one message the model is shown, after Stalwart's own AI stage: sender, Reply-To, subject, whether it
/// answers a thread or carries an unsubscribe option, link texts with their real destination hosts, attachment names
/// and a body cut to <see cref="MaxBodyChars"/>. Quoted replies are dropped. SPF, DKIM and DMARC are there when the hook
/// could check them, with whether the From domain is verified.
/// </summary>
internal static partial class MessageFacts
{
    internal const int MaxBodyChars = 6000;
    internal const int MaxLinks = 20;
    internal const int MaxAttachments = 10;

    public static JsonObject From(InboundMessage message, bool includeAuthentication = true)
    {
        ArgumentNullException.ThrowIfNull(message);
        MimeMessage mime = Parse(message);
        var facts = new JsonObject
        {
            ["from"] = Address(mime.From),
            ["envelopeFrom"] = message.MailFrom,
            ["replyTo"] = Address(mime.ReplyTo),
            ["to"] = Address(mime.To),
            ["recipientCount"] = message.Recipients.Count,
            ["subject"] = mime.Subject,
            ["isReply"] = !string.IsNullOrEmpty(mime.InReplyTo) || mime.References.Count > 0,
            ["listUnsubscribe"] = mime.Headers.Contains("List-Unsubscribe"),
            ["clientIp"] = message.ClientIp,
        };
        if (includeAuthentication && message.Authentication is { } auth)
        {
            facts["authentication"] = new JsonObject
            {
                ["spf"] = auth.Spf,
                ["dkim"] = auth.Dkim,
                ["dmarc"] = auth.Dmarc,
                ["fromDomainVerified"] = auth.FromDomainVerified,
            };
        }

        string? html = mime.HtmlBody;
        string text = mime.TextBody ?? (html is null ? string.Empty : HtmlToText(html));
        facts["links"] = Links(html, text);
        facts["attachments"] = new JsonArray([.. mime.Attachments.Take(MaxAttachments).Select(static a => (JsonNode)new JsonObject
        {
            ["name"] = a is MimePart part ? part.FileName : a.ContentDisposition?.FileName,
            ["type"] = a.ContentType.MimeType,
        })]);
        facts["body"] = Cut(TrimQuotes(text));
        return facts;
    }

    private static MimeMessage Parse(InboundMessage message)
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

        raw.Append("\r\n").Append(message.Contents);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw.ToString()));
        try
        {
            return MimeMessage.Load(stream);
        }
        catch (FormatException)
        {
            // Not parseable as MIME: the body as plain text is still worth classifying.
            var fallback = new MimeMessage();
            fallback.Body = new TextPart("plain") { Text = message.Contents };
            return fallback;
        }
    }

    private static JsonObject? Address(InternetAddressList list) =>
        list.Mailboxes.FirstOrDefault() is { } mailbox
            ? new JsonObject { ["name"] = string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name, ["address"] = mailbox.Address, ["domain"] = mailbox.Domain }
            : null;

    /// <summary>Link texts and the hosts they really go to (HTML anchors first, then bare URLs in the text).</summary>
    private static JsonArray Links(string? html, string text)
    {
        var links = new List<(string Text, string Host)>();
        if (html is not null)
        {
            foreach (Match anchor in AnchorPattern().Matches(html))
            {
                if (Uri.TryCreate(WebUtility.HtmlDecode(anchor.Groups["href"].Value), UriKind.Absolute, out Uri? url) && url.Scheme is "http" or "https")
                {
                    links.Add((Collapse(HtmlToText(anchor.Groups["text"].Value)), url.Host));
                }
            }
        }

        foreach (Match bare in UrlPattern().Matches(text))
        {
            if (Uri.TryCreate(bare.Value, UriKind.Absolute, out Uri? url))
            {
                links.Add((string.Empty, url.Host));
            }
        }

        return new JsonArray([.. links.Distinct().Take(MaxLinks).Select(static l => (JsonNode)new JsonObject { ["text"] = l.Text.Length > 120 ? l.Text[..120] : l.Text, ["host"] = l.Host })]);
    }

    internal static string HtmlToText(string html)
    {
        string text = ScriptPattern().Replace(html, " ");
        text = BreakPattern().Replace(text, "\n");
        text = TagPattern().Replace(text, " ");
        return WebUtility.HtmlDecode(text);
    }

    /// <summary>Drops quoted lines and everything after a signature or a forwarded/reply header block.</summary>
    internal static string TrimQuotes(string text)
    {
        var kept = new StringBuilder();
        foreach (string line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string trimmed = line.TrimEnd();
            if (trimmed == "-- " || trimmed == "--" || ReplyHeaderPattern().IsMatch(trimmed))
            {
                break;
            }

            if (!trimmed.StartsWith('>'))
            {
                kept.Append(trimmed).Append('\n');
            }
        }

        return Collapse(kept.ToString());
    }

    private static string Cut(string text) => text.Length <= MaxBodyChars ? text : text[..MaxBodyChars];

    private static string Collapse(string text) => BlankPattern().Replace(SpacePattern().Replace(text, " "), "\n\n").Trim();

    [GeneratedRegex("""<a\b[^>]*?href\s*=\s*["'](?<href>[^"']+)["'][^>]*>(?<text>.*?)</a>""", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AnchorPattern();

    [GeneratedRegex(@"https?://[^\s<>""')\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"<(script|style)\b.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ScriptPattern();

    [GeneratedRegex(@"<(br|/p|/div|/tr|/li|/h\d)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BreakPattern();

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^(On .+ wrote:|-{2,} ?(Original|Forwarded) [Mm]essage ?-{2,}|From: .+)$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ReplyHeaderPattern();

    [GeneratedRegex(@"[ \t ]+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"\n\s*\n+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BlankPattern();
}
