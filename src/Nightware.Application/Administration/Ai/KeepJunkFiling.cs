using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Ai;

/// <summary>
/// The console's periodic check (ADR 0010 D5): while the spam hook is on, every mailbox, including ones created since the
/// last Apply, runs the Nightware script that files junk. Nothing happens in native mode or with AI off. Runs as the
/// console itself, not as an admin.
/// </summary>
public sealed class KeepJunkFiling(IMailAi mail, IMailboxJunkFiling filing)
{
    /// <returns>The sweep's report, or null when the hook is not on.</returns>
    public async Task<Result<JunkFilingReport?>> ExecuteAsync(CancellationToken cancellationToken)
    {
        Result<MailAiState> state = await mail.GetAsync(cancellationToken).ConfigureAwait(false);
        if (!state.IsSuccess)
        {
            return state.Error;
        }

        if (state.Value.Mode != MailAiMode.Hook)
        {
            return Result<JunkFilingReport?>.Success(null);
        }

        Result<JunkFilingReport> report = await filing.EnsureAllAsync(cancellationToken).ConfigureAwait(false);
        return report.IsSuccess ? Result<JunkFilingReport?>.Success(report.Value) : report.Error;
    }
}
