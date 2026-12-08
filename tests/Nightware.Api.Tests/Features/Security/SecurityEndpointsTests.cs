using System.Net;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

using Nightware.Api.Tests.Support;
using Nightware.Application.Directory;
using Nightware.Application.Security;
using Nightware.Domain.Directory;
using Nightware.Domain.Kernel;
using Nightware.Domain.Security;

namespace Nightware.Api.Tests.Features.Security;

/// <summary>ADR 0010 D6: <c>POST security/threatSubmission/emailThreats</c> reports the message <c>messageUrl</c> names.</summary>
public sealed class SecurityEndpointsTests : IAsyncLifetime
{
    private const string Path = "/beta/security/threatSubmission/emailThreats";
    private const string UserId = "4a7c1f9e-2b3d-4e5f-8a9b-0c1d2e3f4a5b";
    private static readonly DateTimeOffset Created = new(2026, 6, 1, 10, 10, 0, TimeSpan.Zero);

    private readonly IThreatReporter _reporter = Substitute.For<IThreatReporter>();
    private readonly IUserDirectory _directory = Substitute.For<IUserDirectory>();
    private readonly CapturingLoggerProvider _logs = new();
    private TestHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _reporter.ReportAsync(Arg.Any<MailboxRef>(), Arg.Any<MessageId>(), Arg.Any<ThreatCategory>(), Arg.Any<CancellationToken>())
            .Returns(c => new ThreatSubmission("sub-1", c.ArgAt<ThreatCategory>(2), c.ArgAt<MessageId>(1), Created));
        _directory.GetAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new DirectoryUser(UserId, "Me", "me@example.com") { Mail = "Me@Example.com" });
        _host = await TestHost.StartAsync(s => s.AddSingleton(_reporter).AddSingleton(_directory).AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(_logs));
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private Task<HttpResponseMessage> PostAsync(string json, string path = Path) =>
        _host.AuthorizedClient().PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), Ct);

    private static string Body(string category, string messageUrl, string? type = "#microsoft.graph.security.emailUrlThreatSubmission") =>
        $$"""{{{(type is null ? "" : $"\"@odata.type\":\"{type}\",")}}"category":"{{category}}","recipientEmailAddress":"me@example.com","messageUrl":"{{messageUrl}}"}""";

    [Fact]
    public async Task Each_report_is_audited_with_who_reported_what_and_never_the_content()
    {
        _reporter.ReportAsync(Arg.Any<MailboxRef>(), Arg.Any<MessageId>(), Arg.Any<ThreatCategory>(), Arg.Any<CancellationToken>())
            .Returns(c => new ThreatSubmission("sub-1", c.ArgAt<ThreatCategory>(2), c.ArgAt<MessageId>(1), Created)
            {
                InternetMessageId = "abc@paypa1.example",
                Sender = "security@paypa1.example",
            });

        (await PostAsync(Body("phishing", $"https://graph.microsoft.com/beta/users/{UserId}/messages/m-1"))).StatusCode.ShouldBe(HttpStatusCode.Created);

        CapturedLog audit = _logs.Entries.Single(e => e.Category == "Nightware.Audit.ThreatReports");
        audit.Text.ShouldContain("threat.reported");
        audit.Text.ShouldContain("category=phishing");
        audit.Text.ShouldContain("messageId=m-1");
        audit.Text.ShouldContain("internetMessageId=abc@paypa1.example");
        audit.Text.ShouldContain("sender=security@paypa1.example");
        audit.Text.ShouldContain("mailbox=");
    }

    [Fact]
    public async Task A_failed_report_is_audited_as_failed()
    {
        _reporter.ReportAsync(Arg.Any<MailboxRef>(), Arg.Any<MessageId>(), Arg.Any<ThreatCategory>(), Arg.Any<CancellationToken>()).Returns(Error.NotFound("gone"));

        await PostAsync(Body("spam", $"https://graph.microsoft.com/beta/users/{UserId}/messages/m-1"));

        _logs.Entries.Single(e => e.Category == "Nightware.Audit.ThreatReports").Text.ShouldContain("threat.report-failed");
    }

    [Theory]
    [InlineData("/beta/security/threatSubmission/emailThreats")]
    [InlineData("/v1.0/security/threatSubmission/emailThreats")]
    public async Task A_phishing_report_names_the_message_by_its_url_and_answers_201(string path)
    {
        var url = $"https://graph.microsoft.com/beta/users/{UserId}/messages/m-1";

        var response = await PostAsync(Body("phishing", url), path);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await response.ReadObjectAsync();
        body["@odata.type"]!.GetValue<string>().ShouldBe("#microsoft.graph.security.emailUrlThreatSubmission");
        body.Str("id").ShouldBe("sub-1");
        body.Str("category").ShouldBe("phishing");
        body.Str("status").ShouldBe("succeeded");
        body.Str("contentType").ShouldBe("email");
        body.Str("source").ShouldBe("user");
        body.Str("createdDateTime").ShouldBe("2026-06-01T10:10:00Z");
        body.Str("recipientEmailAddress").ShouldBe("me@example.com");
        body.Str("messageUrl").ShouldBe(url);
        body["@odata.context"]!.GetValue<string>().ShouldEndWith("$metadata#security/threatSubmission/emailThreats/$entity");
        await _reporter.Received(1).ReportAsync(new MailboxRef("me@example.com"), new MessageId("m-1"), ThreatCategory.Phishing, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("spam", ThreatCategory.Spam)]
    [InlineData("malware", ThreatCategory.Malware)]
    [InlineData("notJunk", ThreatCategory.NotJunk)]
    public async Task Every_category_is_passed_on(string category, ThreatCategory expected)
    {
        var response = await PostAsync(Body(category, "https://graph.microsoft.com/v1.0/me/messages/m-2", type: null));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await response.ReadObjectAsync()).Str("category").ShouldBe(category);
        await _reporter.Received(1).ReportAsync(new MailboxRef(TestHost.UserEmail), new MessageId("m-2"), expected, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_shared_mailbox_is_named_by_its_address()
    {
        var response = await PostAsync(Body("spam", "https://graph.microsoft.com/beta/users/Shared%40example.com/messages/m-3"));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        await _reporter.Received(1).ReportAsync(new MailboxRef("shared@example.com"), new MessageId("m-3"), ThreatCategory.Spam, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"category":"phishing","messageUrl":"not a url"}""", "messageUrl")]
    [InlineData("""{"category":"phishing","messageUrl":"https://graph.microsoft.com/beta/users/x/events/e"}""", "messageUrl")]
    [InlineData("""{"category":"phishing"}""", "messageUrl")]
    [InlineData("""{"category":"unknownFutureValue","messageUrl":"https://graph.microsoft.com/beta/me/messages/m"}""", "category")]
    [InlineData("""{"@odata.type":"#microsoft.graph.security.emailContentThreatSubmission","category":"spam","fileContent":"eA=="}""", "emailUrlThreatSubmission")]
    public async Task A_submission_that_names_no_message_is_400(string json, string target)
    {
        var response = await PostAsync(json);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.ReadObjectAsync()).Str("error.message")!.ShouldContain(target);
        await _reporter.DidNotReceiveWithAnyArgs().ReportAsync(default, default, default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_user_the_directory_does_not_know_is_404()
    {
        _directory.GetAsync("nobody", Arg.Any<CancellationToken>()).Returns(Error.NotFound("no such user"));

        var response = await PostAsync(Body("spam", "https://graph.microsoft.com/beta/users/nobody/messages/m"));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_message_the_mailbox_does_not_have_is_404()
    {
        _reporter.ReportAsync(Arg.Any<MailboxRef>(), new MessageId("gone"), Arg.Any<ThreatCategory>(), Arg.Any<CancellationToken>())
            .Returns(Error.NotFound("The message was not found."));

        var response = await PostAsync(Body("spam", "https://graph.microsoft.com/beta/me/messages/gone"));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Still_requires_authentication()
    {
        var response = await _host.Client.PostAsync(Path, null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
