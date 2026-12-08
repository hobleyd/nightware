using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Nightware.Application.Security;

namespace Nightware.Adapters.Jmap.Security;

internal static class JmapSecurityServiceCollectionExtensions
{
    /// <summary>Registers this feature's port implementations: threat submission (ADR 0010 D6).</summary>
    public static IServiceCollection AddJmapSecurity(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IThreatReporter, JmapThreatReporter>();
        return services;
    }
}
