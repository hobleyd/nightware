using Nightware.Api.Features.Security.Dto;
using Nightware.Domain.Kernel;
using Nightware.Domain.Security;

namespace Nightware.Api.Tests.Features.Security;

public sealed class ThreatSubmissionDtosTests
{
    [Theory]
    [InlineData("spam", ThreatCategory.Spam)]
    [InlineData("phishing", ThreatCategory.Phishing)]
    [InlineData("malware", ThreatCategory.Malware)]
    [InlineData("notJunk", ThreatCategory.NotJunk)]
    public void Categories_round_trip_with_graph_names(string name, ThreatCategory category)
    {
        ThreatCategories.TryParse(name, out var parsed).ShouldBeTrue();
        parsed.ShouldBe(category);
        ThreatCategories.ToGraph(category).ShouldBe(name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Phishing")]
    [InlineData("unknownFutureValue")]
    public void Other_names_are_not_categories(string? name) =>
        ThreatCategories.TryParse(name, out _).ShouldBeFalse();

    [Fact]
    public void The_answer_echoes_the_request_and_reports_success()
    {
        var created = new DateTimeOffset(2026, 6, 1, 10, 10, 0, TimeSpan.Zero);

        var dto = EmailThreatSubmissionDto.From(new ThreatSubmission("id-1", ThreatCategory.Malware, new MessageId("m"), created), "me@example.com", "https://x/me/messages/m");

        dto.ShouldBe(new EmailThreatSubmissionDto
        {
            Id = "id-1",
            CreatedDateTime = created,
            Category = "malware",
            RecipientEmailAddress = "me@example.com",
            Status = "succeeded",
            MessageUrl = "https://x/me/messages/m",
        });
        dto.ODataType.ShouldBe("#microsoft.graph.security.emailUrlThreatSubmission");
        dto.ContentType.ShouldBe("email");
        dto.Source.ShouldBe("user");
    }
}
