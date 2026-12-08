using Microsoft.Extensions.DependencyInjection;

using Nightware.Adapters.Jmap.Security;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Security;

namespace Nightware.Adapters.Jmap.Tests.Security;

public sealed class JmapSecurityServiceCollectionExtensionsTests
{
    [Fact]
    public async Task The_threat_reporter_is_the_jmap_one()
    {
        await using var host = new JmapTestHost();
        using var scope = host.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<IThreatReporter>().ShouldBeOfType<JmapThreatReporter>();
    }
}
