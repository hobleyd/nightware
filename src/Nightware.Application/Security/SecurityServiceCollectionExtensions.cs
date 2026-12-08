using Microsoft.Extensions.DependencyInjection;

namespace Nightware.Application.Security;

public static class SecurityServiceCollectionExtensions
{
    /// <summary>Registers the Security use cases: threat submission (ADR 0010 D6).</summary>
    public static IServiceCollection AddSecurityUseCases(this IServiceCollection services)
    {
        services.AddScoped<ReportThreat>();
        return services;
    }
}
