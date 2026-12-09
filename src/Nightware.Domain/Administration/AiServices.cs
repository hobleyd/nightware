namespace Nightware.Domain.Administration;

/// <summary>The kinds of AI service the console can configure (ADR 0010 D1).</summary>
public enum AiProviderKind
{
    /// <summary>Ollama's native API; Nextcloud reaches its OpenAI-compatible <c>/v1</c>.</summary>
    Ollama,

    /// <summary>Any OpenAI-compatible server, cloud or local; the base URL includes <c>/v1</c>.</summary>
    OpenAiCompatible,

    Anthropic,

    Gemini,

    /// <summary>TypeSafe's Jev "System One" wire: laya-mlx through its bridge. A typed-decision model, not a chat model.</summary>
    TypeSafe,
}

public static class AiProviderKinds
{
    public static IReadOnlyList<AiProviderKind> All { get; } =
        [AiProviderKind.Ollama, AiProviderKind.OpenAiCompatible, AiProviderKind.Anthropic, AiProviderKind.Gemini, AiProviderKind.TypeSafe];

    public static string Key(this AiProviderKind kind) => kind switch
    {
        AiProviderKind.Ollama => "ollama",
        AiProviderKind.OpenAiCompatible => "openai",
        AiProviderKind.Anthropic => "anthropic",
        AiProviderKind.Gemini => "gemini",
        AiProviderKind.TypeSafe => "typesafe",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string Name(this AiProviderKind kind) => kind switch
    {
        AiProviderKind.Ollama => "Ollama",
        AiProviderKind.OpenAiCompatible => "OpenAI-compatible",
        AiProviderKind.Anthropic => "Anthropic",
        AiProviderKind.Gemini => "Google Gemini",
        AiProviderKind.TypeSafe => "Type 1 model (laya-mlx)",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static bool TryParse(string? key, out AiProviderKind kind)
    {
        foreach (AiProviderKind candidate in All)
        {
            if (string.Equals(candidate.Key(), key?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }

    /// <summary>Whether Nextcloud's integration_openai can use the service for summaries (it speaks OpenAI-compatible chat only).</summary>
    public static bool ServesNextcloud(this AiProviderKind kind) => kind is AiProviderKind.Ollama or AiProviderKind.OpenAiCompatible;

    /// <summary>
    /// Whether the admin names a model. laya-mlx's bridge serves exactly one and answers without being told which, so
    /// for <see cref="AiProviderKind.TypeSafe"/> the model is empty (or, where a server must be told, the one the
    /// bridge lists).
    /// </summary>
    public static bool NeedsModel(this AiProviderKind kind) => kind != AiProviderKind.TypeSafe;

    /// <summary>Whether the service needs a base URL (the cloud providers have a default).</summary>
    public static bool NeedsUrl(this AiProviderKind kind) => kind is AiProviderKind.Ollama or AiProviderKind.TypeSafe or AiProviderKind.OpenAiCompatible;

    /// <summary>The OpenAI-compatible base URL Nextcloud is given for the service: Ollama's <c>/v1</c>, otherwise the URL as entered.</summary>
    public static Uri? OpenAiBase(this AiProviderKind kind, Uri? url) => kind switch
    {
        AiProviderKind.Ollama when url is not null => new Uri(url.AbsoluteUri.TrimEnd('/') + "/v1"),
        AiProviderKind.OpenAiCompatible => url,
        _ => null,
    };
}

/// <summary>An AI service as configured: kind, base URL as the containers reach it (null: the provider's default) and model. Never the key.</summary>
public sealed record AiEndpoint(AiProviderKind Kind, Uri? Url, string Model)
{
    public bool SameAs(AiEndpoint? other) =>
        other is not null && other.Kind == Kind && string.Equals(other.Model, Model, StringComparison.Ordinal)
        && string.Equals(other.Url?.AbsoluteUri.TrimEnd('/'), Url?.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>How Stalwart classifies inbound mail with AI (ADR 0010 D2).</summary>
public enum MailAiMode
{
    /// <summary>No AI classification.</summary>
    Off,

    /// <summary>Stalwart's own AI spam stage (<c>x:SpamAi</c>), which needs an Enterprise licence.</summary>
    Native,

    /// <summary>Nightware's MTA hook (community edition).</summary>
    Hook,
}

/// <summary>Whether a verdict decides the message's spam score, or is only logged and added as a header (native mode).</summary>
public enum MailAiScoring
{
    Automatic,
    Shadow,
}

/// <summary>An OpenAI-compatible speech-to-text service (Nextcloud's recording transcripts).</summary>
public sealed record AiTranscription(Uri Url, string Model);
