using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Ai;

/// <summary>
/// The mail server's AI classification (ADR 0010 D2–D4): Stalwart's own AI spam stage when it is licensed, otherwise
/// Nightware's MTA hook. The adapter never sees a key it does not write: the hook's configuration arrives sealed.
/// </summary>
public interface IMailAi
{
    Task<Result<MailAiState>> GetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes the <c>nightware</c> model and turns Stalwart's AI spam stage on with it. The Nightware hook is left as it is
    /// (the caller keeps it switched off, holding the services). A null <see cref="NativeMailAi.ApiKey"/> keeps the stored
    /// key (the model's kind and URL are unchanged).
    /// </summary>
    Task<Result> UseNativeAsync(NativeMailAi settings, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the Nightware hook (creating or updating it). Switched on, Stalwart's own AI stage and model are turned off;
    /// switched off, they are left as they are.
    /// </summary>
    Task<Result> UseHookAsync(MailAiHook hook, CancellationToken cancellationToken);

    /// <summary>Removes the Nightware hook and model and turns Stalwart's AI stage off.</summary>
    Task<Result> TurnOffAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks Stalwart to classify a sample phishing message (<c>ClassifySpam</c>) and reports whether its AI stage ran.
    /// Only meaningful in <see cref="MailAiMode.Native"/>.
    /// </summary>
    Task<Result<MailAiProbe>> ProbeAsync(CancellationToken cancellationToken);
}

/// <summary>
/// What Stalwart holds. <see cref="SealedHookConfig"/> is the hook's sealed configuration (<see cref="AiServicesConfig"/>),
/// there whether the hook is switched on (<see cref="MailAiMode.Hook"/>) or only holds the services.
/// </summary>
public sealed record MailAiState(bool Licensed, MailAiMode Mode)
{
    /// <summary>The <c>nightware</c> model, when there is one.</summary>
    public AiEndpoint? NativeEndpoint { get; init; }

    public bool NativeHasApiKey { get; init; }

    public MailAiScoring Scoring { get; init; } = MailAiScoring.Automatic;

    public string? SealedHookConfig { get; init; }
}

public sealed record NativeMailAi(AiEndpoint Endpoint, string? ApiKey, MailAiScoring Scoring);

/// <summary>
/// The hook as written: where Stalwart sends messages, its sealed configuration, and the networks it skips. A hook that is
/// not <see cref="Enabled"/> is kept switched off (its <c>enable</c> expression is <c>false</c>; Stalwart then never calls
/// it, verified on 1.1.0): it only holds the sealed AI services while mail uses the built-in filter or Stalwart's own stage.
/// </summary>
public sealed record MailAiHook(Uri Url, string SealedConfig, IReadOnlyList<string> SkipNetworks)
{
    public bool Enabled { get; init; } = true;
}

/// <summary>Whether Stalwart's AI stage ran on the sample (<c>aiGate</c>), and its verdict.</summary>
public sealed record MailAiProbe(bool Ran, string? Gate, string? Verdict);

/// <summary>
/// Nextcloud's recording transcripts and summaries (integration_openai and Talk's <c>call_recording_*</c>).
/// Keys are write-only: a null key keeps the stored one.
/// </summary>
public interface IGroupwareAi
{
    Task<Result<GroupwareAiState>> GetAsync(CancellationToken cancellationToken);

    Task<Result> ApplyAsync(GroupwareAiChange change, CancellationToken cancellationToken);

    /// <summary>Turns transcripts and summaries off and disables integration_openai.</summary>
    Task<Result> TurnOffAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Nextcloud as read. <see cref="ServiceUrl"/> is the OpenAI-compatible base it calls for summaries;
/// <see cref="SummaryModel"/> is null while summaries are off.
/// </summary>
public sealed record GroupwareAiState(bool Enabled)
{
    public Uri? ServiceUrl { get; init; }

    public string? SummaryModel { get; init; }

    public bool HasApiKey { get; init; }

    public AiTranscription? Transcription { get; init; }

    public bool HasTranscriptionApiKey { get; init; }

    public bool TranscriptsOn { get; init; }

    public bool SummariesOn { get; init; }
}

/// <summary>
/// What Nextcloud is given. <see cref="ServiceUrl"/> is never empty (the app takes empty for OpenAI's own); with no summary
/// service it is the transcription URL. Null keys keep the stored ones; an empty key clears it.
/// </summary>
public sealed record GroupwareAiChange(Uri ServiceUrl, string? SummaryModel, string? ApiKey, AiTranscription Transcription, string? TranscriptionApiKey);

/// <summary>Where Stalwart reaches the console's spam hook, and the networks whose mail it never sends there.</summary>
public sealed class AiOptions
{
    public const string SectionName = "Ai";

    /// <summary>The hook as Stalwart reaches it, on the stack's own network (never through Caddy).</summary>
    public Uri SpamHookUrl { get; set; } = new("http://nightware-admin:8080/internal/spam-hook");

    /// <summary>Networks (CIDR) whose unauthenticated mail skips the hook: the stack's own subnet.</summary>
    public IList<string> SkipNetworks { get; } = [];

    /// <summary>
    /// How often the console checks, while the hook is on, that every mailbox files junk, so mailboxes created since the
    /// last Apply (here or in Stalwart) join within this time. Zero turns the check off.
    /// </summary>
    public TimeSpan JunkFilingInterval { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Makes every mailbox run Nightware's Sieve script, whose first test files what the spam hook judged junk into Junk
/// (ADR 0010 D5). A mailbox whose own filter is active is left alone and named, never switched off; one whose active
/// Nightware script already files junk is not rewritten.
/// </summary>
public interface IMailboxJunkFiling
{
    Task<Result<JunkFilingReport>> EnsureAllAsync(CancellationToken cancellationToken);
}

/// <param name="Ensured">Mailboxes whose Nightware script now files junk.</param>
/// <param name="OwnFilter">Addresses of mailboxes with another active filter, left alone.</param>
/// <param name="Failed">Addresses whose script could not be written.</param>
public sealed record JunkFilingReport(int Ensured, IReadOnlyList<string> OwnFilter, IReadOnlyList<string> Failed)
{
    /// <summary>How many of <see cref="Ensured"/> had to be written this time; the rest already filed junk.</summary>
    public int Written { get; init; }
}
