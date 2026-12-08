using Microsoft.Extensions.Time.Testing;

using Nightware.Adapters.Jmap.Mail.Write;
using Nightware.Adapters.Jmap.Security;
using Nightware.Adapters.Jmap.Tests.Mail.Write.Support;
using Nightware.Domain.Kernel;
using Nightware.Domain.Security;

namespace Nightware.Adapters.Jmap.Tests.Security;

/// <summary>ADR 0010 D6: a report is the caller's own move into Junk (or back to the Inbox), through the real message writer.</summary>
public sealed class JmapThreatReporterTests : IAsyncLifetime
{
    private static readonly MailboxRef Alice = new("alice@nightware.localhost");
    private static readonly MessageId Id = new("e.qaaaaaf");
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);
    private readonly FakeJmapServer _jmap = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _jmap.Locate(Id.Value, "qaaaaaf");
        _jmap.OnFixture("Mailbox/get", "mailbox-get.json");
        _jmap.OnFixture("Email/set", "email-set-updated.json");
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _jmap.DisposeAsync();

    private JmapThreatReporter Reporter() => new(new JmapMailMessageWriter(_jmap.Client(), _jmap.Locator), new FakeTimeProvider(Now));

    private void StubEmail(string mailboxIds, string keywords = """{"$seen":true}""") =>
        _jmap.On("Email/get", $$"""{"accountId":"c","state":"s1","list":[{"id":"qaaaaaf","keywords":{{keywords}},"messageId":["m1@example.com"],"from":[{"name":"X","email":"x@paypa1.example"}],"mailboxIds":{{mailboxIds}}}],"notFound":[]}""");

    [Theory]
    [InlineData(ThreatCategory.Spam, """{"mailboxIds":{"c":true}}""")]
    [InlineData(ThreatCategory.Phishing, """{"mailboxIds":{"c":true},"keywords/$phishing":true}""")]
    [InlineData(ThreatCategory.Malware, """{"mailboxIds":{"c":true},"keywords/$malware":true}""")]
    public async Task Junk_categories_move_the_message_into_junk_and_phishing_and_malware_are_marked(ThreatCategory category, string patch)
    {
        StubEmail("""{"a":true}""");

        var submission = await Reporter().ReportAsync(Alice, Id, category, Ct);

        submission.IsSuccess.ShouldBeTrue();
        submission.Value.Category.ShouldBe(category);
        submission.Value.MessageId.ShouldBe(Id);
        submission.Value.CreatedDateTime.ShouldBe(Now);
        submission.Value.Status.ShouldBe("succeeded");
        submission.Value.InternetMessageId.ShouldBe("m1@example.com");
        submission.Value.Sender.ShouldBe("x@paypa1.example");
        Guid.TryParse(submission.Value.Id, out _).ShouldBeTrue();
        _jmap.Single("Email/set")["update"]!["qaaaaaf"]!.ToJsonString().ShouldBe(patch);
    }

    [Fact]
    public async Task Not_junk_moves_the_message_back_to_the_inbox()
    {
        StubEmail("""{"c":true}""");

        (await Reporter().ReportAsync(Alice, Id, ThreatCategory.NotJunk, Ct)).IsSuccess.ShouldBeTrue();

        _jmap.Single("Email/set")["update"]!["qaaaaaf"]!.ToJsonString()
            .ShouldBe("""{"mailboxIds":{"a":true},"keywords/$phishing":null,"keywords/$malware":null}""");
    }

    [Fact]
    public async Task A_plain_move_back_to_the_inbox_clears_the_report_marks_and_other_moves_keep_them()
    {
        var writer = new JmapMailMessageWriter(_jmap.Client(), _jmap.Locator);
        StubEmail("""{"c":true}""", """{"$seen":true,"$phishing":true}""");

        (await writer.MoveAsync(Alice, Id, new Nightware.Domain.Mail.FolderRef.WellKnown(Nightware.Domain.Mail.WellKnownFolder.Inbox), Ct)).IsSuccess.ShouldBeTrue();

        _jmap.Single("Email/set")["update"]!["qaaaaaf"]!.ToJsonString()
            .ShouldBe("""{"mailboxIds":{"a":true},"keywords/$phishing":null,"keywords/$malware":null}""");
    }

    [Fact]
    public async Task A_plain_move_of_an_unmarked_message_to_the_inbox_touches_no_keywords()
    {
        var writer = new JmapMailMessageWriter(_jmap.Client(), _jmap.Locator);
        StubEmail("""{"c":true}""");

        (await writer.MoveAsync(Alice, Id, new Nightware.Domain.Mail.FolderRef.WellKnown(Nightware.Domain.Mail.WellKnownFolder.Inbox), Ct)).IsSuccess.ShouldBeTrue();

        _jmap.Single("Email/set")["update"]!["qaaaaaf"]!.ToJsonString().ShouldBe("""{"mailboxIds":{"a":true}}""");
    }

    [Fact]
    public async Task A_message_already_in_junk_stays_there()
    {
        StubEmail("""{"c":true}""");

        (await Reporter().ReportAsync(Alice, Id, ThreatCategory.Spam, Ct)).IsSuccess.ShouldBeTrue();

        _jmap.Single("Email/set")["update"]!["qaaaaaf"]!.ToJsonString().ShouldBe("""{"mailboxIds":{"c":true}}""");
    }

    [Fact]
    public async Task Each_report_gets_its_own_id()
    {
        StubEmail("""{"a":true}""");
        var reporter = Reporter();

        var first = await reporter.ReportAsync(Alice, Id, ThreatCategory.Spam, Ct);
        var second = await reporter.ReportAsync(Alice, Id, ThreatCategory.Spam, Ct);

        first.Value.Id.ShouldNotBe(second.Value.Id);
    }

    [Fact]
    public async Task A_message_the_server_no_longer_has_is_404()
    {
        _jmap.On("Email/get", """{"accountId":"c","state":"s1","list":[],"notFound":["qaaaaaf"]}""");

        (await Reporter().ReportAsync(Alice, Id, ThreatCategory.Phishing, Ct)).Error!.Kind.ShouldBe(ErrorKind.NotFound);
        _jmap.Calls().ShouldNotContain(c => c.Method == "Email/set");
    }
}
