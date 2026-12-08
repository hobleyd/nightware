using Microsoft.Extensions.Logging;

using Nightware.Adapters.Jmap.Core;
using Nightware.Adapters.Jmap.Core.Protocol;
using Nightware.Adapters.Jmap.Core.Requests;
using Nightware.Adapters.Jmap.Core.Session;
using Nightware.Adapters.Jmap.Mail.Rules;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Administration;

/// <summary>
/// <see cref="IMailboxJunkFiling"/> with the console's credential: each user account's Nightware script is rewritten from
/// the rules and reply it already holds, through the same <see cref="NightwareSieve"/> the façade uses, so it gains the
/// junk test and becomes the active script; an active script that already has it is left as it is. Lists have no
/// mailbox and are skipped.
/// </summary>
internal sealed partial class StalwartJunkFiling(IStalwartManagementClient management, ILogger<StalwartJunkFiling> logger) : IMailboxJunkFiling
{
    public async Task<Result<JunkFilingReport>> EnsureAllAsync(CancellationToken cancellationToken)
    {
        Result<JmapSession> session = await management.GetSessionAsync(cancellationToken).ConfigureAwait(false);
        if (!session.IsSuccess)
        {
            return session.Error;
        }

        Result<List<StalwartAccount>> accounts = await StalwartMailboxAccounts.ListAsync(management, cancellationToken).ConfigureAwait(false);
        if (!accounts.IsSuccess)
        {
            return accounts.Error;
        }

        int ensured = 0;
        int written = 0;
        List<string> own = [];
        List<string> failed = [];
        foreach (StalwartAccount user in accounts.Value)
        {
            string address = user.EmailAddress!;
            JmapAccount account = ManagedAccount.For(session.Value, user.Id, address);
            var jmap = new ManagedAccountJmapClient(management, account);
            var sieve = new NightwareSieve(jmap, new ManagedAccountBlobs(management, account.Session));
            Result<LoadedFilter> loaded = await sieve.LoadAsync(account, cancellationToken).ConfigureAwait(false);
            if (loaded.IsSuccess && loaded.Value.ForeignActiveScript is not null)
            {
                own.Add(address);
                continue;
            }

            if (loaded.IsSuccess && loaded.Value is { Exists: true, IsActive: true, FilesJunk: true })
            {
                ensured++;
                continue;
            }

            Result saved = loaded.IsSuccess
                ? await SaveAsync(jmap, sieve, account, loaded.Value, cancellationToken).ConfigureAwait(false)
                : Result.Failure(loaded.Error!);
            if (saved.IsSuccess)
            {
                ensured++;
                written++;
            }
            else
            {
                LogFailed(logger, address, saved.Error!.Kind);
                failed.Add(address);
            }
        }

        LogEnsured(logger, ensured, written, own.Count, failed.Count);
        return new JunkFilingReport(ensured, own, failed) { Written = written };
    }

    /// <summary>
    /// Rewrites the script from what it holds. While it is absent or inactive Stalwart's <c>VacationResponse</c> decides the
    /// automatic reply, so that reply is carried over, as the rule store does: turning junk filing on never changes a reply.
    /// </summary>
    internal static async Task<Result> SaveAsync(IJmapClient jmap, NightwareSieve sieve, JmapAccount account, LoadedFilter loaded, CancellationToken cancellationToken)
    {
        FilterState state = loaded.State;
        if (!loaded.Exists || !loaded.IsActive)
        {
            Result<Nightware.Domain.MailboxSettings.AutoReplySetting> vacation = await JmapMessageRuleStore.VacationAsync(jmap, account, cancellationToken).ConfigureAwait(false);
            if (!vacation.IsSuccess)
            {
                return vacation.Error!;
            }

            state = state with { AutoReply = vacation.Value };
        }

        return await sieve.SaveAsync(account, loaded, state, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Junk filing: {Ensured} mailboxes run Nightware's script ({Written} written now), {Own} keep their own filter, {Failed} failed")]
    private static partial void LogEnsured(ILogger logger, int ensured, int written, int own, int failed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Junk filing could not write {Address}'s Nightware script ({Kind})")]
    private static partial void LogFailed(ILogger logger, string address, ErrorKind kind);
}
