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

/// <summary>What a service answered for the test message, and how long it took.</summary>
public sealed record AiServiceTest(string Category, double Confidence, TimeSpan Took)
{
    /// <summary>The test message is phishing: a service that says so is working as the classifier needs.</summary>
    public bool Recognised => SpamCategories.IsDangerous(Category);
}

/// <summary>
/// Tries an AI service from the AI page (global admins only): the service as entered classifies a plain phishing sample
/// the same way the spam hook would, and the page shows its verdict and time. A key typed on the page is used;
/// otherwise the stored one, only for the same kind of service at the same URL.
/// </summary>
public sealed class TestAiService(IAdminActor actor, IMessageClassifier classifier, IMailAi mail, ISecretSealer sealer, TimeProvider time)
{
    /// <summary>A plain phishing sample (<c>.example</c> domains, a documentation address).</summary>
    internal static readonly InboundMessage Sample = new(
        "203.0.113.7",
        "security@paypa1-verify.example",
        ["test@nightware.invalid"],
        [
            KeyValuePair.Create("From", " \"PayPal Security\" <security@paypa1-verify.example>\r\n"),
            KeyValuePair.Create("To", " test@nightware.invalid\r\n"),
            KeyValuePair.Create("Subject", " Urgent: your account has been limited\r\n"),
            KeyValuePair.Create("Content-Type", " text/plain; charset=utf-8\r\n"),
        ],
        "We detected unusual activity and limited your PayPal account.\r\nConfirm your password and card details within 24 hours at http://paypa1-verify.example/login\r\n")
    {
        Authentication = new SenderAuthentication("none", "none", "none"),
    };

    public async Task<Result<AiServiceTest>> ExecuteAsync(string? kindKey, string? url, string? model, string? apiKey, CancellationToken cancellationToken)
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
            return Error.Validation($"Enter the {kind.Name()} server's base URL to test it.", "url");
        }

        if (kind.NeedsModel() && string.IsNullOrWhiteSpace(model))
        {
            return Error.Validation("Choose a model to test.", "model");
        }

        string? key = string.IsNullOrWhiteSpace(apiKey) ? await StoredKeyAsync(kind, baseUrl, cancellationToken).ConfigureAwait(false) : apiKey.Trim();
        var config = new SpamHookConfig(kind, baseUrl, kind.NeedsModel() ? model!.Trim() : string.Empty, key);
        long started = time.GetTimestamp();
        Result<MessageVerdict> verdict;
        try
        {
            verdict = await classifier.ClassifyAsync(config, Sample, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error.Validation("The service did not answer in time.", "url");
        }

        return verdict.IsSuccess
            ? new AiServiceTest(verdict.Value.Category, verdict.Value.Confidence, time.GetElapsedTime(started))
            : Error.Validation(verdict.Error!.Message, "url");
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
