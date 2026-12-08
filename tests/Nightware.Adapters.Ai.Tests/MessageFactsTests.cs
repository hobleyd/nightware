using System.Text.Json.Nodes;

using Nightware.Application.Administration.Ai;

namespace Nightware.Adapters.Ai.Tests;

public sealed class MessageFactsTests
{
    private static InboundMessage Message(string contents, params (string Name, string Value)[] headers) =>
        new("203.0.113.7", "bounce@sender.example", ["alice@acme.example", "bob@acme.example"], [.. headers.Select(static h => KeyValuePair.Create(h.Name, " " + h.Value + "\r\n"))], contents);

    [Fact]
    public void A_multipart_message_gives_sender_reply_to_links_attachments_and_text()
    {
        const string body = "--b\r\nContent-Type: multipart/alternative; boundary=\"a\"\r\n\r\n" +
            "--a\r\nContent-Type: text/plain\r\n\r\nPlease pay the attached invoice today.\r\n> earlier quote\r\n-- \r\nSignature\r\n" +
            "--a\r\nContent-Type: text/html\r\n\r\n<p>Pay <a href=\"https://pay.evil.example/x?y=1\">your Microsoft invoice</a></p>\r\n--a--\r\n" +
            "--b\r\nContent-Type: application/zip; name=\"invoice.zip\"\r\nContent-Disposition: attachment; filename=\"invoice.zip\"\r\nContent-Transfer-Encoding: base64\r\n\r\nUEsDBA==\r\n--b--\r\n";

        JsonObject facts = MessageFacts.From(Message(body,
            ("From", "\"Microsoft Billing\" <billing@m1crosoft.example>"),
            ("Reply-To", "payments@other.example"),
            ("To", "alice@acme.example"),
            ("Subject", "Invoice"),
            ("List-Unsubscribe", "<mailto:u@m1crosoft.example>"),
            ("MIME-Version", "1.0"),
            ("Content-Type", "multipart/mixed; boundary=\"b\"")));

        facts["from"]!["name"]!.GetValue<string>().ShouldBe("Microsoft Billing");
        facts["from"]!["domain"]!.GetValue<string>().ShouldBe("m1crosoft.example");
        facts["replyTo"]!["address"]!.GetValue<string>().ShouldBe("payments@other.example");
        facts["recipientCount"]!.GetValue<int>().ShouldBe(2);
        facts["listUnsubscribe"]!.GetValue<bool>().ShouldBeTrue();
        facts["isReply"]!.GetValue<bool>().ShouldBeFalse();
        JsonObject link = facts["links"]![0]!.AsObject();
        link["text"]!.GetValue<string>().ShouldBe("your Microsoft invoice");
        link["host"]!.GetValue<string>().ShouldBe("pay.evil.example");
        facts["attachments"]![0]!["name"]!.GetValue<string>().ShouldBe("invoice.zip");
        string text = facts["body"]!.GetValue<string>();
        text.ShouldBe("Please pay the attached invoice today.");
    }

    [Fact]
    public void Html_only_mail_is_read_as_text_without_scripts()
    {
        JsonObject facts = MessageFacts.From(Message("<html><style>p{}</style><script>alert(1)</script><p>Hello&nbsp;there</p><br>Visit https://shop.example/now</html>", ("Content-Type", "text/html"), ("In-Reply-To", "<a@b>")));

        facts["body"]!.GetValue<string>().ShouldBe("Hello there\n\nVisit https://shop.example/now");
        facts["isReply"]!.GetValue<bool>().ShouldBeTrue();
        facts["links"]!.AsArray().Select(static l => l!["host"]!.GetValue<string>()).ShouldBe(["shop.example"]);
    }

    [Fact]
    public void Long_bodies_are_cut_and_quoted_replies_dropped()
    {
        string body = new string('a', MessageFacts.MaxBodyChars + 500) + "\r\nOn Mon, Bob wrote:\r\n> secret thread";

        string text = MessageFacts.From(Message(body, ("Subject", "x"))).AsObject()["body"]!.GetValue<string>();

        text.Length.ShouldBe(MessageFacts.MaxBodyChars);
        text.ShouldNotContain("secret");
    }

    [Fact]
    public void Headers_without_a_trailing_line_break_still_parse() =>
        MessageFacts.From(new InboundMessage(null, null, [], [KeyValuePair.Create("Subject", " Plain")], "text"))["subject"]!.GetValue<string>().ShouldBe("Plain");

    [Fact]
    public void Authentication_results_are_there_when_the_hook_had_them()
    {
        MessageFacts.From(Message("hi", ("Subject", "x"))).ContainsKey("authentication").ShouldBeFalse();

        JsonObject facts = MessageFacts.From(Message("hi", ("Subject", "x")) with { Authentication = new SenderAuthentication("pass", "fail", "pass") });

        facts["authentication"]!.ToJsonString().ShouldBe("""{"spf":"pass","dkim":"fail","dmarc":"pass","fromDomainVerified":true}""");
        MessageFacts.From(Message("hi") with { Authentication = new SenderAuthentication("pass", "pass", "pass") }, includeAuthentication: false).ContainsKey("authentication").ShouldBeFalse();
    }
}
