using Microsoft.Extensions.DependencyInjection;

using Nightware.Application.Administration.Ai;

namespace Nightware.Adapters.Ai;

public static class AiAdapterServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IMessageClassifier"/> for the console's spam hook (ADR 0010 D3) and <see cref="IAiModelCatalog"/> for the AI page's model list. The service, model and key come
    /// with each call (sealed in the hook's request), so there are no options here. No retries: the hook has one deadline.
    /// </summary>
    public static IServiceCollection AddAiClassifier(this IServiceCollection services)
    {
        services.AddHttpClient<IMessageClassifier, AiMessageClassifier>(static http => http.Timeout = ClassifyInboundMessage.Deadline)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddHttpClient<IAiModelCatalog, AiModelCatalog>(static http => http.Timeout = AiModelCatalog.Timeout + TimeSpan.FromSeconds(2))
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        return services;
    }
}
