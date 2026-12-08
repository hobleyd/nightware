namespace Nightware.Adapters.Jmap.Mail.Write;

/// <summary>
/// The JMAP keywords a phishing or malware report leaves on a message (ADR 0010 D6), so it stays apart from ordinary
/// junk. A message moved back to the Inbox, by a "not junk" report or a plain move, loses both.
/// </summary>
internal static class ReportMarks
{
    /// <summary>IANA's registered IMAP keyword for phishing (RFC 9051 registry), in JMAP's lower case.</summary>
    public const string Phishing = "$phishing";

    /// <summary>Nightware's mark for a message reported as malware.</summary>
    public const string Malware = "$malware";

    public static IReadOnlyDictionary<string, bool> Cleared { get; } = new Dictionary<string, bool> { [Phishing] = false, [Malware] = false };

    /// <summary>Whether <paramref name="keywords"/> carries either mark.</summary>
    public static bool AnyIn(IReadOnlyDictionary<string, bool>? keywords) =>
        keywords is not null && ((keywords.TryGetValue(Phishing, out var p) && p) || (keywords.TryGetValue(Malware, out var m) && m));
}
