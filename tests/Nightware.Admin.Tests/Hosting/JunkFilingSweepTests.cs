using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Nightware.Admin.Hosting;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Tests.Hosting;

public sealed class JunkFilingSweepTests : IAsyncDisposable
{
    private readonly IMailAi _mail = Substitute.For<IMailAi>();
    private readonly IMailboxJunkFiling _filing = Substitute.For<IMailboxJunkFiling>();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly ServiceProvider _provider;

    public JunkFilingSweepTests()
    {
        _provider = new ServiceCollection().AddScoped(_ => new KeepJunkFiling(_mail, _filing)).BuildServiceProvider();
        _mail.GetAsync(Ct).ReturnsForAnyArgs(new MailAiState(false, MailAiMode.Hook));
        _filing.EnsureAllAsync(Ct).ReturnsForAnyArgs(new JunkFilingReport(2, [], []) { Written = 1 });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    private JunkFilingSweep Sweep(TimeSpan interval)
    {
        var options = new AiOptions { JunkFilingInterval = interval };
        return new JunkFilingSweep(_provider.GetRequiredService<IServiceScopeFactory>(), options, _time, NullLogger<JunkFilingSweep>.Instance);
    }

    [Fact]
    public async Task It_sweeps_at_start_and_again_each_interval()
    {
        using JunkFilingSweep sweep = Sweep(TimeSpan.FromMinutes(15));
        await sweep.StartAsync(Ct);
        await WaitForCallsAsync(1);

        _time.Advance(TimeSpan.FromMinutes(15));
        await WaitForCallsAsync(2);

        await sweep.StopAsync(Ct);
    }

    [Fact]
    public async Task A_zero_interval_turns_it_off()
    {
        using JunkFilingSweep sweep = Sweep(TimeSpan.Zero);
        await sweep.StartAsync(Ct);
        await sweep.StopAsync(Ct);

        await _filing.DidNotReceiveWithAnyArgs().EnsureAllAsync(Ct);
    }

    [Fact]
    public async Task A_failing_or_throwing_sweep_does_not_escape()
    {
        using JunkFilingSweep sweep = Sweep(TimeSpan.FromMinutes(15));
        _mail.GetAsync(Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));
        await sweep.SweepAsync(Ct);

        _mail.GetAsync(Ct).ReturnsForAnyArgs<Task<Result<MailAiState>>>(_ => throw new InvalidOperationException("boom"));
        await Should.NotThrowAsync(() => sweep.SweepAsync(Ct));
    }

    private async Task WaitForCallsAsync(int count)
    {
        for (int i = 0; i < 200 && _filing.ReceivedCalls().Count() < count; i++)
        {
            await Task.Delay(10, Ct);
        }

        _filing.ReceivedCalls().Count().ShouldBe(count);
    }
}
