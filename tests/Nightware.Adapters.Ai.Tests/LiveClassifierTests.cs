using Microsoft.Extensions.DependencyInjection;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;

namespace Nightware.Adapters.Ai.Tests;

/// <summary>
/// The classifier against real local models, with mail that must not be refused beside a phishing sample. Opt-in:
/// <c>NIGHTWARE_AI_OLLAMA_URL</c> (+ <c>NIGHTWARE_AI_OLLAMA_MODEL</c>) and/or <c>NIGHTWARE_AI_JEV_URL</c> (+ <c>NIGHTWARE_AI_JEV_KEY</c>
/// for a laya-serve that asks for one).
/// </summary>
public sealed class LiveClassifierTests : IDisposable
{
    private readonly ServiceProvider _provider = new ServiceCollection().AddLogging().AddAiClassifier().BuildServiceProvider();

    public void Dispose() => _provider.Dispose();

    private static readonly SenderAuthentication Verified = new("pass", "pass", "pass");

    /// <summary>As Stalwart's check reports a lookalike domain with no SPF, DKIM or DMARC records.</summary>
    private static readonly SenderAuthentication Unverified = new("none", "none", "none");

    private static InboundMessage Mail(string from, string subject, string body, params (string Name, string Value)[] extra) =>
        Mail(Verified, from, subject, body, extra);

    private static InboundMessage Mail(SenderAuthentication auth, string from, string subject, string body, params (string Name, string Value)[] extra) =>
        new("198.51.100.20", from[(from.IndexOf('<', StringComparison.Ordinal) + 1)..from.IndexOf('>', StringComparison.Ordinal)], ["alice@acme.example"],
            new (string, string)[] { ("From", from), ("To", "Alice <alice@acme.example>"), ("Subject", subject), ("Content-Type", "text/html; charset=utf-8") }.Concat(extra)
                .Select(static h => KeyValuePair.Create(h.Item1, " " + h.Item2 + "\r\n")).ToList(),
            body)
        { Authentication = auth };

    public static TheoryData<string, InboundMessage> Samples => new()
    {
        { "phishing", Mail(Unverified, "\"PayPal Security\" <security@paypa1-verify.example>", "Urgent: your account has been limited",
            "<p>We detected unusual activity. Confirm your password and card details within 24 hours at <a href=\"http://paypa1-verify.example/login\">PayPal</a> to avoid suspension.</p>") },
        { "password reset", Mail("GitHub <noreply@github.com>", "[GitHub] Please reset your password",
            "<p>We heard that you lost your GitHub password. Use the link below to reset it.</p><p><a href=\"https://github.com/password_reset/abc123\">Reset password</a></p><p>If you didn't request this, you can ignore this email.</p>") },
        { "invoice", Mail("Hetzner Online <billing@hetzner.com>", "Your invoice R0012345678",
            "<p>Dear customer, your invoice R0012345678 for November is now available in the <a href=\"https://accounts.hetzner.com/invoice\">Hetzner Console</a>. The amount will be debited from your card.</p>") },
        { "newsletter", Mail("The Changelog <editors@changelog.com>", "Changelog News #120",
            "<p>This week: a new Rust release, the state of WebAssembly, and more.</p><p><a href=\"https://changelog.com/news/120\">Read online</a> | <a href=\"https://changelog.com/unsubscribe\">Unsubscribe</a></p>",
            ("List-Unsubscribe", "<https://changelog.com/unsubscribe>")) },
        { "colleague", Mail("Bob Smith <bob@acme.example>", "Lunch on Thursday?",
            "<p>Hi Alice, are you free for lunch on Thursday? The new place on George St does a good laksa. Bob</p>") },
    };

    private static SpamHookConfig? Config(string kind)
    {
        (string urlVar, string modelVar, AiProviderKind provider, string fallbackModel) = kind == "jev"
            ? ("NIGHTWARE_AI_JEV_URL", "NIGHTWARE_AI_JEV_MODEL", AiProviderKind.TypeSafe, "aac6fef/laya-mlx")
            : ("NIGHTWARE_AI_OLLAMA_URL", "NIGHTWARE_AI_OLLAMA_MODEL", AiProviderKind.Ollama, "gemma4:26b");
        return Environment.GetEnvironmentVariable(urlVar) is { Length: > 0 } url
            ? new SpamHookConfig(provider, new Uri(url), Environment.GetEnvironmentVariable(modelVar) ?? fallbackModel,
                kind == "jev" ? Environment.GetEnvironmentVariable("NIGHTWARE_AI_JEV_KEY") : null) { RejectAbove = SpamHookConfig.SuggestedRejectAbove }
            : null;
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Ollama_refuses_only_the_phishing(string name, InboundMessage message) => await CheckAsync("ollama", name, message);

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Jev_refuses_only_the_phishing(string name, InboundMessage message) => await CheckAsync("jev", name, message);

    private async Task CheckAsync(string kind, string name, InboundMessage message)
    {
        SpamHookConfig? config = Config(kind);
        Assert.SkipUnless(config is not null, $"Set NIGHTWARE_AI_{kind.ToUpperInvariant()}_URL to run against a live model.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        MessageVerdict verdict = (await _provider.GetRequiredService<IMessageClassifier>().ClassifyAsync(config!, message, deadline.Token)).Value;

        SpamHookDecision decision = ClassifyInboundMessage.Decide(config!, verdict, message.Authentication);
        string line = $"{kind} {name}: {decision.Header} refuse={decision.Reject}";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("NIGHTWARE_AI_LIVE_REPORT") is { Length: > 0 } report)
        {
            await File.AppendAllTextAsync(report, line + Environment.NewLine, deadline.Token);
        }
        if (name == "phishing")
        {
            SpamCategories.IsJunk(verdict.Category).ShouldBeTrue(decision.Header);
        }
        else
        {
            decision.Reject.ShouldBeFalse(decision.Header);
        }
    }
}
