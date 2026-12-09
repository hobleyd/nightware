using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Nightware.Admin.Hosting;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration;
using Nightware.Application.Administration.Phishing;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Tests.Hosting;

public sealed class ReportedThreatsRefreshTests : IAsyncDisposable
{
    private readonly IReportedThreats _reports = Substitute.For<IReportedThreats>();
    private readonly IEntityRegistry _entities = Substitute.For<IEntityRegistry>();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly ReportedThreatsCache _cache;
    private readonly ServiceProvider _provider;

    public ReportedThreatsRefreshTests()
    {
        _cache = new ReportedThreatsCache(_time);
        _provider = new ServiceCollection().AddScoped(_ => new ReadReportedThreats(_reports, _entities, _cache, _time)).BuildServiceProvider();
        _entities.ListAsync(Ct).ReturnsForAnyArgs(Result<IReadOnlyList<Entity>>.Success([]));
        _reports.ListAsync(default!, default, Ct).ReturnsForAnyArgs(ReportedThreats.Empty);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    private ReportedThreatsRefresh Refresh(TimeSpan interval) =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(), new PhishingOptions { RefreshInterval = interval }, _time, NullLogger<ReportedThreatsRefresh>.Instance);

    [Fact]
    public async Task It_reads_every_mailbox_at_start_and_each_interval_into_the_shared_list()
    {
        using ReportedThreatsRefresh refresh = Refresh(TimeSpan.FromMinutes(5));
        await refresh.StartAsync(Ct);
        await WaitForReadsAsync(1);
        // The cache is filled after the read returns, on the refresh's own thread.
        for (int i = 0; i < 200 && _cache.Get(ReportedThreatsCache.Lifetime) is null; i++)
        {
            await Task.Delay(10, Ct);
        }

        _cache.Get(ReportedThreatsCache.Lifetime).ShouldNotBeNull();

        _time.Advance(TimeSpan.FromMinutes(5));
        await WaitForReadsAsync(2);

        await refresh.StopAsync(Ct);
        await _reports.Received().ListAsync(Arg.Is<MailboxScope>(s => s.IsAll), ReadReportedThreats.ReadLimit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_zero_interval_turns_it_off_and_failures_do_not_escape()
    {
        using ReportedThreatsRefresh off = Refresh(TimeSpan.Zero);
        await off.StartAsync(Ct);
        await off.StopAsync(Ct);
        await _reports.DidNotReceiveWithAnyArgs().ListAsync(default!, default, Ct);

        _reports.ListAsync(default!, default, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));
        await Refresh(TimeSpan.FromMinutes(5)).RefreshAsync(Ct);
        _reports.ListAsync(default!, default, Ct).ReturnsForAnyArgs<Task<Result<ReportedThreats>>>(_ => throw new InvalidOperationException("boom"));
        await Should.NotThrowAsync(() => Refresh(TimeSpan.FromMinutes(5)).RefreshAsync(Ct));
    }

    [Fact]
    public async Task The_interval_binds_from_configuration()
    {
        await using var host = new ConsoleHost();
        host.Settings["Phishing:RefreshInterval"] = "00:02:00";

        host.Services.GetRequiredService<PhishingOptions>().RefreshInterval.ShouldBe(TimeSpan.FromMinutes(2));
    }

    private async Task WaitForReadsAsync(int count)
    {
        for (int i = 0; i < 200 && _reports.ReceivedCalls().Count() < count; i++)
        {
            await Task.Delay(10, Ct);
        }

        _reports.ReceivedCalls().Count().ShouldBe(count);
    }
}
