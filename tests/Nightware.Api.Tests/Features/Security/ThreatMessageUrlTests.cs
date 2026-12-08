using Nightware.Api.Features.Security;
using Nightware.Domain.Kernel;

namespace Nightware.Api.Tests.Features.Security;

public sealed class ThreatMessageUrlTests
{
    [Theory]
    [InlineData("https://graph.microsoft.com/beta/users/4a7c/messages/AAMk=", "4a7c", "AAMk=")]
    [InlineData("https://graph.microsoft.com/v1.0/users/shared%40example.com/messages/m1", "shared@example.com", "m1")]
    [InlineData("https://nightware.example/users/a@b.c/messages/m%2Fx", "a@b.c", "m/x")]
    [InlineData("https://graph.microsoft.com/beta/me/messages/m2", null, "m2")]
    [InlineData("https://graph.microsoft.com/beta/Me/Messages/m3?x=1", null, "m3")]
    public void Reads_the_mailbox_and_message(string url, string? user, string message)
    {
        var parsed = ThreatMessageUrl.Parse(url);

        parsed.IsSuccess.ShouldBeTrue();
        parsed.Value.UserSegment.ShouldBe(user);
        parsed.Value.MessageId.ShouldBe(new MessageId(message));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/beta/me/messages/m")]
    [InlineData("https://graph.microsoft.com/beta/me/events/e")]
    [InlineData("https://graph.microsoft.com/beta/users/x/messages")]
    [InlineData("https://graph.microsoft.com/beta/users/x/messages/m/attachments/a")]
    [InlineData("https://graph.microsoft.com/other/me/messages/m")]
    [InlineData("https://graph.microsoft.com/beta/me/mailFolders/inbox/messages/m")]
    public void Anything_else_is_a_validation_error(string? url)
    {
        var parsed = ThreatMessageUrl.Parse(url);

        parsed.IsSuccess.ShouldBeFalse();
        parsed.Error.Kind.ShouldBe(ErrorKind.Validation);
        parsed.Error.Target.ShouldBe("messageUrl");
    }
}
