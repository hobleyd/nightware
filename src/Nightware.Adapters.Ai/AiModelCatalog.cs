using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Ai;

/// <summary>
/// <see cref="IAiModelCatalog"/> over each kind of service's own list: Ollama <c>/api/tags</c> (verified against Ollama
/// on the dev host), OpenAI-compatible <c>/models</c>, the laya-mlx bridge's <c>/v1/models</c> (verified: it lists the one
/// model it serves) or, for laya-serve, which has none, the checkpoints its <c>/health</c> lists as loaded, Anthropic <c>/v1/models</c> and Gemini <c>/v1beta/models</c> (as documented; no keys here to try
/// them). Names only, at most <see cref="MaxModels"/>; a short timeout and no redirects, since the URL is typed by an
/// admin and fetched by the console.
/// </summary>
internal sealed class AiModelCatalog(HttpClient http) : IAiModelCatalog
{
    internal const int MaxModels = 200;

    /// <summary>How long a service has to list its models.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    public async Task<Result<IReadOnlyList<string>>> ListAsync(AiProviderKind kind, Uri? url, string? apiKey, CancellationToken cancellationToken)
    {
        Uri at = kind switch
        {
            AiProviderKind.Ollama => AiMessageClassifier.At(url, null, "api/tags"),
            AiProviderKind.OpenAiCompatible => AiMessageClassifier.At(url, "https://api.openai.com/v1", "models"),
            AiProviderKind.TypeSafe => AiMessageClassifier.At(url, null, "v1/models"),
            AiProviderKind.Anthropic => AiMessageClassifier.At(url, "https://api.anthropic.com", "v1/models?limit=100"),
            AiProviderKind.Gemini => AiMessageClassifier.At(url, "https://generativelanguage.googleapis.com", "v1beta/models?pageSize=200"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, at);
        if (!string.IsNullOrEmpty(apiKey))
        {
            switch (kind)
            {
                case AiProviderKind.Anthropic:
                    request.Headers.Add("x-api-key", apiKey);
                    request.Headers.Add("anthropic-version", "2023-06-01");
                    break;
                case AiProviderKind.Gemini:
                    request.Headers.Add("x-goog-api-key", apiKey);
                    break;
                default:
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    break;
            }
        }
        else if (kind == AiProviderKind.Anthropic)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Timeout);
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token).ConfigureAwait(false);
            if (kind == AiProviderKind.TypeSafe && response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // laya-serve has no /v1/models; its /health (with the key) lists the checkpoints it has loaded.
                return await LoadedAsync(url, apiKey, deadline.Token).ConfigureAwait(false);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Error.Validation(
                    (int)response.StatusCode is 401 or 403
                        ? $"{kind.Name()} refused to list its models: check the API key."
                        : $"{kind.Name()} answered HTTP {(int)response.StatusCode} when asked for its models: check the URL.",
                    "url");
            }

            string body = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            IReadOnlyList<string> names = Read(kind, body);
            return names.Count == 0
                ? Error.Validation($"{kind.Name()} lists no models.", "model")
                : Result<IReadOnlyList<string>>.Success(names);
        }
        catch (HttpRequestException)
        {
            return Error.Validation($"The console cannot reach {at.GetLeftPart(UriPartial.Authority)}: check the URL as the containers reach it.", "url");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error.Validation($"{at.GetLeftPart(UriPartial.Authority)} did not answer in time.", "url");
        }
        catch (JsonException)
        {
            return Error.Validation($"{at.GetLeftPart(UriPartial.Authority)} did not answer like a {kind.Name()} server.", "url");
        }
    }

    /// <summary>The checkpoints a laya-serve has loaded: <c>loaded</c> in its <c>/health</c> (verified on laya 0.5.13).</summary>
    private async Task<Result<IReadOnlyList<string>>> LoadedAsync(Uri? url, string? apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AiMessageClassifier.At(url, null, "health"));
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return Error.Validation(
                (int)response.StatusCode is 401 or 403
                    ? "The Type 1 model refused the request: check the API key."
                    : $"The Type 1 model answered HTTP {(int)response.StatusCode}: check the URL.",
                "url");
        }

        JsonNode? root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        IReadOnlyList<string> loaded = [.. Items(root?["loaded"]).Select(static m => Text(m)).OfType<string>().Where(static n => n.Length > 0)];
        return loaded.Count > 0
            ? Result<IReadOnlyList<string>>.Success(loaded)
            : Error.Validation("The Type 1 model answered, but names no models: without its API key it says only that it is up.", "url");
    }

    /// <summary>The model names in a list answer, sorted and without duplicates.</summary>
    internal static IReadOnlyList<string> Read(AiProviderKind kind, string body)
    {
        JsonNode? root = JsonNode.Parse(body);
        IEnumerable<string?> names = kind switch
        {
            AiProviderKind.Ollama => Items(root?["models"]).Select(static m => Text(m?["name"]) ?? Text(m?["model"])),
            AiProviderKind.Gemini => Items(root?["models"]).Select(static m => Text(m?["name"]) is { } n && n.StartsWith("models/", StringComparison.Ordinal) ? n[7..] : Text(m?["name"])),
            _ => Items(root?["data"]).Select(static m => Text(m?["id"])),
        };
        return [.. names.OfType<string>().Where(static n => n.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Take(MaxModels)];
    }

    private static JsonArray Items(JsonNode? node) => node as JsonArray ?? [];

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
