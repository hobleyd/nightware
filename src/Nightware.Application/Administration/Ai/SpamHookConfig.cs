using System.Text.Json;
using System.Text.Json.Serialization;

using Nightware.Domain.Administration;

namespace Nightware.Application.Administration.Ai;

/// <summary>
/// What the spam hook needs to classify a message (ADR 0010 D4). It travels sealed in the hook's own request header, so
/// Stalwart holds it, nothing else does, and only the console's key ring opens it.
/// </summary>
public sealed record SpamHookConfig(AiProviderKind Kind, Uri? Url, string Model, string? ApiKey)
{
    /// <summary>The Data Protection purpose the configuration is sealed under.</summary>
    public const string SealPurpose = "ai-spam-hook";

    /// <summary>The request header the sealed configuration rides in.</summary>
    public const string HeaderName = "X-Nightware-Ai-Config";

    /// <summary>
    /// The refusal threshold the page suggests. Refusing is off until an admin sets one: most models' confidence is
    /// their own say-so, not a probability (gemma answers 1.00 for everything), so a threshold on it guards nothing.
    /// </summary>
    public const double SuggestedRejectAbove = 0.95;

    /// <summary>Confidence at or above which phishing and malware are refused at SMTP; null (the default) never refuses.</summary>
    public double? RejectAbove { get; init; }

    /// <summary>Confidence at or above which a junk category files the message into Junk.</summary>
    public double JunkAbove { get; init; } = 0.65;

    public AiEndpoint Endpoint => new(Kind, Url, Model);

    public string Seal(ISecretSealer sealer)
    {
        ArgumentNullException.ThrowIfNull(sealer);
        var wire = new Wire(Kind.Key(), Url?.AbsoluteUri, Model, ApiKey, RejectAbove, JunkAbove);
        return sealer.Seal(SealPurpose, JsonSerializer.Serialize(wire, SpamHookJson.Default.Wire));
    }

    /// <summary>The configuration in <paramref name="sealedConfig"/>, or null when it does not open or does not read.</summary>
    public static SpamHookConfig? Unseal(ISecretSealer sealer, string? sealedConfig)
    {
        ArgumentNullException.ThrowIfNull(sealer);
        if (string.IsNullOrWhiteSpace(sealedConfig) || !sealer.TryUnseal(SealPurpose, sealedConfig, out string json))
        {
            return null;
        }

        try
        {
            Wire? wire = JsonSerializer.Deserialize(json, SpamHookJson.Default.Wire);
            if (wire is null || !AiProviderKinds.TryParse(wire.Kind, out AiProviderKind kind) || (kind.NeedsModel() && string.IsNullOrWhiteSpace(wire.Model)))
            {
                return null;
            }

            Uri? url = wire.Url is null ? null : Uri.TryCreate(wire.Url, UriKind.Absolute, out Uri? parsed) ? parsed : null;
            return new SpamHookConfig(kind, url, wire.Model ?? string.Empty, string.IsNullOrEmpty(wire.ApiKey) ? null : wire.ApiKey)
            {
                RejectAbove = wire.RejectAbove,
                JunkAbove = wire.JunkAbove ?? 0.65,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal sealed record Wire(string Kind, string? Url, string Model, string? ApiKey, double? RejectAbove, double? JunkAbove);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SpamHookConfig.Wire))]
internal sealed partial class SpamHookJson : JsonSerializerContext;
