using Nightware.Application.Administration.Phishing;

namespace Nightware.Admin.Hosting;

/// <summary>
/// Reads every mailbox's phishing reports at start and every <see cref="PhishingOptions.RefreshInterval"/>, so the
/// Phishing reports page shows the shared list at once instead of walking the mailboxes while an admin waits
/// (ADR 0010 D6). A failed read is logged and tried again next time; nothing here stops the console.
/// </summary>
internal sealed partial class ReportedThreatsRefresh(IServiceScopeFactory scopes, PhishingOptions options, TimeProvider time, ILogger<ReportedThreatsRefresh> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.RefreshInterval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.RefreshInterval, time);
        do
        {
            await RefreshAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            var read = scope.ServiceProvider.GetRequiredService<ReadReportedThreats>();
            // Reuses a read an admin triggered moments ago rather than walking the mailboxes twice.
            var result = await read.RefreshAsync(ReportedThreatsCache.MinimumGap, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                LogFailed(logger, result.Error.Message);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogCrashed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Phishing reports could not be read in the background: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Phishing report refresh failed")]
    private static partial void LogCrashed(ILogger logger, Exception exception);
}
