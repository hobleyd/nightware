using System.Text.Json.Serialization;

using Nightware.Domain.Security;

namespace Nightware.Api.Features.Security.Dto;

/// <summary>The body of <c>POST security/threatSubmission/emailThreats</c>: an <c>emailUrlThreatSubmission</c>.</summary>
public sealed record EmailThreatSubmissionRequestDto
{
    [JsonPropertyName("@odata.type")]
    public string? ODataType { get; init; }

    public string? Category { get; init; }

    public string? RecipientEmailAddress { get; init; }

    public string? MessageUrl { get; init; }
}

/// <summary>
/// Graph <c>emailUrlThreatSubmission</c> as Nightware answers it. The report is the junk (or not-junk) move itself,
/// done before the answer, so <c>status</c> is <c>succeeded</c> rather than Microsoft's <c>pending</c>.
/// </summary>
public sealed record EmailThreatSubmissionDto
{
    public const string UrlSubmissionType = "#microsoft.graph.security.emailUrlThreatSubmission";

    [JsonPropertyName("@odata.type")]
    public string ODataType { get; init; } = UrlSubmissionType;

    public required string Id { get; init; }

    public required DateTimeOffset CreatedDateTime { get; init; }

    public string ContentType { get; init; } = "email";

    public required string Category { get; init; }

    public string? RecipientEmailAddress { get; init; }

    public required string Status { get; init; }

    public string Source { get; init; } = "user";

    public required string MessageUrl { get; init; }

    public static EmailThreatSubmissionDto From(ThreatSubmission submission, string? recipientEmailAddress, string messageUrl)
    {
        ArgumentNullException.ThrowIfNull(submission);
        return new EmailThreatSubmissionDto
        {
            Id = submission.Id,
            CreatedDateTime = submission.CreatedDateTime,
            Category = ThreatCategories.ToGraph(submission.Category),
            RecipientEmailAddress = recipientEmailAddress,
            Status = submission.Status,
            MessageUrl = messageUrl,
        };
    }
}

/// <summary>Graph's <c>submissionCategory</c> names.</summary>
public static class ThreatCategories
{
    public static bool TryParse(string? value, out ThreatCategory category)
    {
        switch (value)
        {
            case "spam":
                category = ThreatCategory.Spam;
                return true;
            case "phishing":
                category = ThreatCategory.Phishing;
                return true;
            case "malware":
                category = ThreatCategory.Malware;
                return true;
            case "notJunk":
                category = ThreatCategory.NotJunk;
                return true;
            default:
                category = default;
                return false;
        }
    }

    public static string ToGraph(ThreatCategory category) => category switch
    {
        ThreatCategory.Spam => "spam",
        ThreatCategory.Phishing => "phishing",
        ThreatCategory.Malware => "malware",
        ThreatCategory.NotJunk => "notJunk",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown threat category."),
    };
}
