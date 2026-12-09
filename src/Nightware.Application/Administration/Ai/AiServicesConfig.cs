using System.Text.Json;
using System.Text.Json.Serialization;

using Nightware.Domain.Administration;

namespace Nightware.Application.Administration.Ai;

/// <summary>What inbound mail is classified with: the mail server's built-in spam filter alone, or with one AI service.</summary>
public enum MailClassifier
{
    BuiltIn,
    Llm,
    TypeOne,
}

/// <summary>An AI service as kept: where it is, its key, and the confidence at which its phishing verdicts are refused.</summary>
/// <param name="RejectAbove">Per service: a threshold set for one model means nothing for another (ADR 0010 D3).</param>
public sealed record AiServiceSlot(AiEndpoint Endpoint, string? ApiKey, double? RejectAbove);

/// <summary>The transcription server as kept, so turning transcription off does not lose it.</summary>
public sealed record AiTranscriptionSlot(AiTranscription Server, string? ApiKey);

/// <summary>
/// Both AI services the stack can use and which one classifies mail (ADR 0010 D4, amended 2026-12-09): an LLM (Ollama,
/// OpenAI-compatible, Anthropic, Gemini) and a Type 1 model (laya-mlx behind TypeSafe's Jev API), either or both. It is
/// sealed into the Nightware hook's request header, so Stalwart keeps it and only the console's key ring opens it; the
/// hook stays switched off while mail uses the built-in filter or Stalwart's own AI stage, and only holds this then.
/// A configuration sealed before there were two services (one service, used by mail) still opens, into its slot.
/// </summary>
public sealed record AiServicesConfig(AiServiceSlot? Llm, AiServiceSlot? TypeOne, MailClassifier Mail)
{
    public static AiServicesConfig Empty { get; } = new(null, null, MailClassifier.BuiltIn);

    /// <summary>The transcription server, kept whether Nextcloud transcribes with it now or not.</summary>
    public AiTranscriptionSlot? Transcription { get; init; }

    /// <summary>Whether there is anything to keep.</summary>
    public bool IsEmpty => Llm is null && TypeOne is null && Transcription is null;

    /// <summary>The service mail is classified with, or null for the built-in filter alone.</summary>
    public AiServiceSlot? MailService => Mail switch
    {
        MailClassifier.Llm => Llm,
        MailClassifier.TypeOne => TypeOne,
        _ => null,
    };

    /// <summary>What the spam hook classifies with, or null when mail uses the built-in filter alone.</summary>
    public SpamHookConfig? ForHook() =>
        MailService is { } slot
            ? new SpamHookConfig(slot.Endpoint.Kind, slot.Endpoint.Url, slot.Endpoint.Model, slot.ApiKey) { RejectAbove = slot.RejectAbove }
            : null;

    public string Seal(ISecretSealer sealer)
    {
        ArgumentNullException.ThrowIfNull(sealer);
        var wire = new Wire(Version: 2, Slot(Llm), Slot(TypeOne), Mail switch
        {
            MailClassifier.Llm => "llm",
            MailClassifier.TypeOne => "type1",
            _ => "builtin",
        })
        {
            Transcription = Transcription is { } t ? new TranscriptionWire(t.Server.Url.AbsoluteUri, t.Server.Model, t.ApiKey) : null,
        };
        return sealer.Seal(SpamHookConfig.SealPurpose, JsonSerializer.Serialize(wire, AiServicesJson.Default.Wire));
    }

    /// <summary>The services in <paramref name="sealedConfig"/>, or null when it does not open or does not read.</summary>
    public static AiServicesConfig? Unseal(ISecretSealer sealer, string? sealedConfig)
    {
        ArgumentNullException.ThrowIfNull(sealer);
        if (string.IsNullOrWhiteSpace(sealedConfig) || !sealer.TryUnseal(SpamHookConfig.SealPurpose, sealedConfig, out string json))
        {
            return null;
        }

        try
        {
            Wire? wire = JsonSerializer.Deserialize(json, AiServicesJson.Default.Wire);
            if (wire is { Version: 2 })
            {
                AiServiceSlot? llm = Slot(wire.Llm);
                AiServiceSlot? typeOne = Slot(wire.TypeOne);
                if ((wire.Llm is not null && llm is null) || (wire.TypeOne is not null && typeOne is null))
                {
                    return null;
                }

                MailClassifier mail = wire.Mail switch
                {
                    "llm" when llm is not null => MailClassifier.Llm,
                    "type1" when typeOne is not null => MailClassifier.TypeOne,
                    _ => MailClassifier.BuiltIn,
                };
                AiTranscriptionSlot? transcription = wire.Transcription is { } t
                    && Uri.TryCreate(t.Url, UriKind.Absolute, out Uri? sttUrl) && !string.IsNullOrWhiteSpace(t.Model)
                    ? new AiTranscriptionSlot(new AiTranscription(sttUrl, t.Model), string.IsNullOrEmpty(t.ApiKey) ? null : t.ApiKey)
                    : null;
                return new AiServicesConfig(llm, typeOne, mail) { Transcription = transcription };
            }
        }
        catch (JsonException)
        {
            return null;
        }

        // Sealed before there were two services: one service, which mail used.
        SpamHookConfig? single = SpamHookConfig.Unseal(sealer, sealedConfig);
        if (single is null)
        {
            return null;
        }

        var slot = new AiServiceSlot(single.Endpoint, single.ApiKey, single.RejectAbove);
        return single.Kind == AiProviderKind.TypeSafe
            ? new AiServicesConfig(null, slot, MailClassifier.TypeOne)
            : new AiServicesConfig(slot, null, MailClassifier.Llm);
    }

    private static SlotWire? Slot(AiServiceSlot? slot) =>
        slot is null ? null : new SlotWire(slot.Endpoint.Kind.Key(), slot.Endpoint.Url?.AbsoluteUri, slot.Endpoint.Model, slot.ApiKey, slot.RejectAbove);

    private static AiServiceSlot? Slot(SlotWire? wire)
    {
        if (wire is null || !AiProviderKinds.TryParse(wire.Kind, out AiProviderKind kind) || (kind.NeedsModel() && string.IsNullOrWhiteSpace(wire.Model)))
        {
            return null;
        }

        Uri? url = wire.Url is null ? null : Uri.TryCreate(wire.Url, UriKind.Absolute, out Uri? parsed) ? parsed : null;
        return new AiServiceSlot(new AiEndpoint(kind, url, wire.Model ?? string.Empty), string.IsNullOrEmpty(wire.ApiKey) ? null : wire.ApiKey, wire.RejectAbove);
    }

    internal sealed record SlotWire(string Kind, string? Url, string? Model, string? ApiKey, double? RejectAbove);

    internal sealed record TranscriptionWire(string Url, string Model, string? ApiKey);

    internal sealed record Wire(int Version, SlotWire? Llm, SlotWire? TypeOne, string Mail)
    {
        public TranscriptionWire? Transcription { get; init; }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AiServicesConfig.Wire))]
internal sealed partial class AiServicesJson : JsonSerializerContext;
