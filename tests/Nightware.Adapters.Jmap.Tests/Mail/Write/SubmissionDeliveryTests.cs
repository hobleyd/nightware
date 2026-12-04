using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Mail.Write;
using Nightware.Domain.Kernel;
using Nightware.Domain.Mail;

namespace Nightware.Adapters.Jmap.Tests.Mail.Write;

public sealed class SubmissionDeliveryTests
{
    private static readonly DeliveryStatus Queued = new("250 2.1.5 Queued", "queued", "unknown");
    private static readonly DeliveryStatus Missing = new("550 5.1.1 Mailbox does not exist", "no", "unknown");

    private static EmailSubmission With(params (string Address, DeliveryStatus Status)[] recipients) => new()
    {
        Id = "b",
        DeliveryStatus = recipients.ToDictionary(r => r.Address, r => r.Status, StringComparer.Ordinal),
    };

    [Fact]
    public void A_submission_without_a_status_counts_as_accepted()
    {
        var delivery = SubmissionDelivery.Of(new EmailSubmission { Id = "b" });

        delivery.Refused.ShouldBeEmpty();
        delivery.AllRefused.ShouldBeFalse();
    }

    [Fact]
    public void Only_recipients_marked_not_delivered_are_refused()
    {
        var delivery = SubmissionDelivery.Of(With(
            ("bob@example.com", Queued),
            ("zed@example.com", Missing),
            ("amy@example.com", new DeliveryStatus(null, "no", null)),
            ("kim@example.com", new DeliveryStatus("250 ok", "unknown", null))));

        delivery.Recipients.ShouldBe(4);
        delivery.AllRefused.ShouldBeFalse();
        delivery.Refused.ShouldBe([new RefusedRecipient("amy@example.com", "refused"), new RefusedRecipient("zed@example.com", "550 5.1.1 Mailbox does not exist")]);
    }

    [Fact]
    public void Every_recipient_refused_means_nothing_was_sent()
    {
        SubmissionDelivery.Of(With(("zed@example.com", Missing))).AllRefused.ShouldBeTrue();
    }

    [Fact]
    public void The_refusal_names_each_recipient_and_the_server_reply()
    {
        var error = SubmissionDelivery.Of(With(("zed@example.com", Missing), ("amy@example.com", Missing))).Refusal();

        error.Kind.ShouldBe(ErrorKind.Validation);
        error.Code.ShouldBe("ErrorInvalidRecipients");
        error.Message.ShouldBe("The message was not sent. The mail server refused amy@example.com (550 5.1.1 Mailbox does not exist); zed@example.com (550 5.1.1 Mailbox does not exist).");
    }

    [Fact]
    public void The_report_is_an_unread_message_from_the_senders_domain_in_the_inbox()
    {
        var report = SubmissionDelivery.Of(With(("bob@example.com", Queued), ("zed@example.com", Missing)))
            .Report("a", new EmailAddress("alice@nightware.localhost", "Alice"), "Q2 numbers");

        report.MailboxIds.ShouldBe(new Dictionary<string, bool> { ["a"] = true });
        report.Keywords.ShouldBeEmpty();
        report.From.ShouldBe([new EmailAddressValue("Mail Delivery System", "MAILER-DAEMON@nightware.localhost")]);
        report.To.ShouldBe([new EmailAddressValue("Alice", "alice@nightware.localhost")]);
        report.Subject.ShouldBe("Undeliverable: Q2 numbers");
        report.TextBody.ShouldHaveSingleItem().PartId.ShouldBe("text");
        var body = report.BodyValues!["text"].Value;
        body.ShouldContain("zed@example.com");
        body.ShouldContain("550 5.1.1 Mailbox does not exist");
        body.ShouldContain("\"Q2 numbers\" was sent to everyone else.");
        body.ShouldNotContain("bob@example.com");
    }

    [Fact]
    public void A_report_for_a_message_without_a_subject_still_reads()
    {
        var report = SubmissionDelivery.Of(With(("bob@example.com", Queued), ("zed@example.com", Missing)))
            .Report("a", new EmailAddress("alice@nightware.localhost"), " ");

        report.Subject.ShouldBe("Undeliverable: (no subject)");
        report.BodyValues!["text"].Value.ShouldContain("It was sent to everyone else.");
    }
}
