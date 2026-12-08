using Nightware.Application.Administration.Ai;

namespace Nightware.Admin.Hosting;

/// <summary>
/// Runs <see cref="KeepJunkFiling"/> at start and every <see cref="AiOptions.JunkFilingInterval"/>, so a mailbox created
/// after the AI page's Apply (by onboarding, a shared mailbox, or in Stalwart) files junk within that time (ADR 0010 D5).
/// A failed sweep is logged and tried again next time; nothing here stops the console.
/// </summary>
internal sealed partial class JunkFilingSweep(IServiceScopeFactory scopes, AiOptions options, TimeProvider time, ILogger<JunkFilingSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.JunkFilingInterval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.JunkFilingInterval, time);
        do
        {
            await SweepAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            var keep = scope.ServiceProvider.GetRequiredService<KeepJunkFiling>();
            var result = await keep.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                LogFailed(logger, result.Error.Message);
            }
            else if (result.Value is { } report && (report.Written > 0 || report.Failed.Count > 0))
            {
                LogSwept(logger, report.Written, report.Failed.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogCrashed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Junk filing sweep: {Written} mailboxes now file junk, {Failed} could not be written")]
    private static partial void LogSwept(ILogger logger, int written, int failed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Junk filing sweep could not run: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Junk filing sweep failed")]
    private static partial void LogCrashed(ILogger logger, Exception exception);
}
