using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Ai;

/// <summary>Asks an AI service which models it offers.</summary>
public interface IAiModelCatalog
{
    /// <summary>
    /// The model names the service lists, sorted; a validation error when the service cannot be asked (a kind without a
    /// list, a URL that does not answer, a key it refuses).
    /// </summary>
    Task<Result<IReadOnlyList<string>>> ListAsync(AiProviderKind kind, Uri? url, string? apiKey, CancellationToken cancellationToken);
}

/// <summary>
/// The models an AI service offers, for the AI page's model list (global admins only). The URL is as the containers
/// reach it, so the console asks, never the browser. A key typed on the page is used; otherwise the classifier's stored
/// one, but only for the same kind of service at the same URL.
/// </summary>
public sealed class ListAiModels(IAdminActor actor, IAiModelCatalog catalog, IMailAi mail, ISecretSealer sealer)
{
    public async Task<Result<IReadOnlyList<string>>> ExecuteAsync(string? kindKey, string? url, string? apiKey, CancellationToken cancellationToken)
    {
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        if (!allowed.IsSuccess)
        {
            return allowed.Error;
        }

        if (!AiProviderKinds.TryParse(kindKey, out AiProviderKind kind))
        {
            return Error.Validation("Choose the kind of AI service from the list.", "kind");
        }

        Uri? baseUrl = null;
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out baseUrl) || baseUrl.Scheme is not ("http" or "https"))
            {
                return Error.Validation("Enter the service's base URL as http(s)://host[:port][/path].", "url");
            }
        }
        else if (kind.NeedsUrl())
        {
            return Error.Validation($"Enter the {kind.Name()} server's base URL to list its models.", "url");
        }

        string? key = string.IsNullOrWhiteSpace(apiKey) ? await StoredKeyAsync(kind, baseUrl, cancellationToken).ConfigureAwait(false) : apiKey.Trim();
        return await catalog.ListAsync(kind, baseUrl, key, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> StoredKeyAsync(AiProviderKind kind, Uri? url, CancellationToken cancellationToken)
    {
        Result<MailAiState> state = await mail.GetAsync(cancellationToken).ConfigureAwait(false);
        AiServicesConfig? stored = state.IsSuccess ? AiServicesConfig.Unseal(sealer, state.Value.SealedHookConfig) : null;
        AiServiceSlot? slot = kind == AiProviderKind.TypeSafe ? stored?.TypeOne : stored?.Llm;
        return slot is not null && slot.Endpoint.Kind == kind
            && string.Equals(slot.Endpoint.Url?.AbsoluteUri.TrimEnd('/'), url?.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            ? slot.ApiKey
            : null;
    }
}
