using System.Globalization;

using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Ai;

/// <summary>An inbound message as Stalwart's MTA hook hands it over at DATA (ADR 0010 D3).</summary>
/// <param name="Headers">Name and raw value (leading space and CRLF included), in order; Stalwart's own headers are not among them.</param>
/// <param name="Contents">The body, after the headers.</param>
public sealed record InboundMessage(string? ClientIp, string? MailFrom, IReadOnlyList<string> Recipients, IReadOnlyList<KeyValuePair<string, string>> Headers, string Contents)
{
    /// <summary>The name the client gave in EHLO/HELO.</summary>
    public string? Helo { get; init; }

    /// <summary>SPF, DKIM and DMARC as checked for this message; null when they could not be checked.</summary>
    public SenderAuthentication? Authentication { get; init; }
}

/// <summary>
/// Sender authentication results, each lower-case as in <c>Authentication-Results</c> (<c>pass</c>, <c>fail</c>,
/// <c>softfail</c>, <c>neutral</c>, <c>temperror</c>, <c>permerror</c>, <c>none</c>). Stalwart leaves its own
/// <c>Authentication-Results</c> out of what it hands the hook, so the hook asks for them (ADR 0010 D3).
/// </summary>
public sealed record SenderAuthentication(string Spf, string Dkim, string Dmarc)
{
    public const string Pass = "pass";

    /// <summary>DMARC passed: the From domain really sent the message (aligned SPF or DKIM).</summary>
    public bool FromDomainVerified => Dmarc == Pass;
}

/// <summary>Checks SPF, DKIM and DMARC for an inbound message as the mail server would.</summary>
public interface ISenderAuthenticator
{
    Task<Result<SenderAuthentication>> CheckAsync(InboundMessage message, CancellationToken cancellationToken);
}

/// <summary>A model's verdict: one of <see cref="SpamCategories.All"/> and its confidence (0–1).</summary>
public sealed record MessageVerdict(string Category, double Confidence);

/// <summary>Asks the configured AI service which category a message belongs to.</summary>
public interface IMessageClassifier
{
    Task<Result<MessageVerdict>> ClassifyAsync(SpamHookConfig config, InboundMessage message, CancellationToken cancellationToken);
}

/// <summary>Stalwart's AI categories (its <c>x:SpamAiProperties.categories</c> defaults), so both modes speak the same verdicts.</summary>
public static class SpamCategories
{
    public const string Legitimate = "legitimate";
    public const string Transactional = "transactional";
    public const string Newsletter = "newsletter";
    public const string UnsolicitedSales = "unsolicited_sales";
    public const string BulkSpam = "bulk_spam";
    public const string Phishing = "phishing";
    public const string Malware = "malware";

    public static IReadOnlyList<string> All { get; } = [Legitimate, Transactional, Newsletter, UnsolicitedSales, BulkSpam, Phishing, Malware];

    /// <summary>What each category means, as Stalwart describes it to its models.</summary>
    public static IReadOnlyDictionary<string, string> Descriptions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Legitimate] = "Personal or business correspondence written for the recipient",
        [Transactional] = "Automated messages triggered by an action of the recipient or an account they hold (receipts, password resets, shipping notices)",
        [Newsletter] = "Bulk content the recipient plausibly subscribed to, from an identifiable organization with an unsubscribe option",
        [UnsolicitedSales] = "Unrequested commercial offers from a real business the recipient has no relationship with",
        [BulkSpam] = "Unsolicited bulk email selling or promoting something, or a scam that does not impersonate someone the recipient deals with",
        [Phishing] = "Email pretending to come from a real bank, company, service or colleague to obtain credentials, payment details or personal information, or to make the recipient open a malicious link",
        [Malware] = "Email whose main purpose is to make the recipient open an attachment or download that infects the computer",
    };

    /// <summary>Categories filed into Junk.</summary>
    public static bool IsJunk(string category) => category is BulkSpam or Phishing or Malware;

    /// <summary>Categories the hook may refuse outright.</summary>
    public static bool IsDangerous(string category) => category is Phishing or Malware;
}

/// <summary>What the hook answers Stalwart: the verdict header to add (none when nothing was decided) and whether to refuse the message.</summary>
public sealed record SpamHookDecision(string? Header, bool Reject)
{
    public static SpamHookDecision Unchanged { get; } = new(null, false);

    /// <summary>The header the verdict goes in; the recipient's Nightware Sieve script files <c>junk=yes</c> into Junk (ADR 0010 D5).</summary>
    public const string HeaderName = "X-Nightware-AI";

    /// <summary>What a refused sender is told.</summary>
    public const string RejectMessage = "Message refused as phishing or malware.";
}

/// <summary>
/// The spam hook's decision for one message (ADR 0010 D3). The configuration arrives sealed with the request; one that
/// does not open, or any failure to classify, leaves the message unchanged (fail open). A sender who forges the verdict
/// header can only file their own mail into Junk, so headers that arrive with the message are left as they are.
/// The sender's SPF, DKIM and DMARC results go to the model with the message; when they cannot be had in
/// <see cref="AuthenticationDeadline"/> the model classifies without them.
/// </summary>
public sealed class ClassifyInboundMessage(ISecretSealer sealer, IMessageClassifier classifier, ISenderAuthenticator authenticator)
{
    /// <summary>
    /// How long one classification may take. Stalwart waits 20 s for the hook (then skips it); the hook answers before
    /// that, accepting the message unchanged when the model is slower.
    /// </summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    /// <summary>How long the authentication check may take of <see cref="Deadline"/>.</summary>
    public static readonly TimeSpan AuthenticationDeadline = TimeSpan.FromSeconds(5);

    public async Task<(SpamHookDecision Decision, Error? Failure)> ExecuteAsync(string? sealedConfig, InboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        AiServicesConfig? services = AiServicesConfig.Unseal(sealer, sealedConfig);
        if (services is null)
        {
            return (SpamHookDecision.Unchanged, Error.Forbidden("The hook's configuration did not open."));
        }

        // A hook kept only to hold the services is never called; if it is, there is nothing to classify with.
        if (services.ForHook() is not { } config)
        {
            return (SpamHookDecision.Unchanged, null);
        }

        message = message with { Authentication = await AuthenticateAsync(message, cancellationToken).ConfigureAwait(false) };
        Result<MessageVerdict> verdict;
        try
        {
            verdict = await classifier.ClassifyAsync(config, message, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (SpamHookDecision.Unchanged, Error.BackendUnavailable("The AI service did not answer in time."));
        }

        if (!verdict.IsSuccess)
        {
            return (SpamHookDecision.Unchanged, verdict.Error);
        }

        return (Decide(config, verdict.Value, message.Authentication), null);
    }

    private async Task<SenderAuthentication?> AuthenticateAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(AuthenticationDeadline);
        try
        {
            Result<SenderAuthentication> checkedResult = await authenticator.CheckAsync(message, deadline.Token).ConfigureAwait(false);
            return checkedResult.IsSuccess ? checkedResult.Value : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The verdict header and whether to refuse. Mail from a DMARC-verified From domain is never refused, only filed: a
    /// verified sender is who it says it is, and a model's mistake about it should cost a trip to Junk, not a bounce.
    /// </summary>
    public static SpamHookDecision Decide(SpamHookConfig config, MessageVerdict verdict, SenderAuthentication? authentication = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(verdict);
        double p = Math.Clamp(verdict.Confidence, 0, 1);
        bool junk = SpamCategories.IsJunk(verdict.Category) && p >= config.JunkAbove;
        bool reject = SpamCategories.IsDangerous(verdict.Category) && config.RejectAbove is { } above && p >= above
            && authentication?.FromDomainVerified != true;
        string header = string.Create(CultureInfo.InvariantCulture, $"{verdict.Category}; p={p:0.00}; junk={(junk ? "yes" : "no")}");
        if (authentication is not null)
        {
            header += $"; dmarc={authentication.Dmarc}";
        }

        return new SpamHookDecision(header, reject);
    }
}
