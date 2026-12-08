using Nightware.Domain.Kernel;

namespace Nightware.Api.Features.Security;

/// <summary>
/// The message a threat submission names: <c>messageUrl</c> is an absolute Graph URL,
/// <c>{root}/[v1.0|beta/]users/{id|upn}/messages/{id}</c> or <c>…/me/messages/{id}</c>. NightMail hardcodes the host to
/// <c>graph.microsoft.com</c>, so the host is not checked; only the path is read.
/// </summary>
public sealed record ThreatMessageUrl(string? UserSegment, MessageId MessageId)
{
    private static readonly HashSet<string> Versions = new(StringComparer.OrdinalIgnoreCase) { "v1.0", "beta" };

    public static Result<ThreatMessageUrl> Parse(string? messageUrl)
    {
        if (string.IsNullOrWhiteSpace(messageUrl) || !Uri.TryCreate(messageUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return Invalid();
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Unescape).ToList();
        var start = segments.FindIndex(static s => s.Equals("users", StringComparison.OrdinalIgnoreCase) || s.Equals("me", StringComparison.OrdinalIgnoreCase));
        if (start < 0 || segments.Take(start).Any(s => !Versions.Contains(s)))
        {
            return Invalid();
        }

        var rest = segments.Skip(start).ToList();
        return rest switch
        {
            [var me, var messages, var id] when IsMe(me) && IsMessages(messages) && id.Length > 0 => new ThreatMessageUrl(null, new MessageId(id)),
            [var users, var user, var messages, var id] when IsUsers(users) && user.Length > 0 && IsMessages(messages) && id.Length > 0 =>
                new ThreatMessageUrl(user, new MessageId(id)),
            _ => Invalid(),
        };
    }

    private static bool IsMe(string segment) => segment.Equals("me", StringComparison.OrdinalIgnoreCase);

    private static bool IsUsers(string segment) => segment.Equals("users", StringComparison.OrdinalIgnoreCase);

    private static bool IsMessages(string segment) => segment.Equals("messages", StringComparison.OrdinalIgnoreCase);

    private static string Unescape(string segment)
    {
        try
        {
            return Uri.UnescapeDataString(segment);
        }
        catch (UriFormatException)
        {
            return segment;
        }
    }

    private static Error Invalid() =>
        Error.Validation("messageUrl must be an absolute Graph URL of a message: …/users/{id}/messages/{id} or …/me/messages/{id}.", "messageUrl");
}
