using System.Collections.Concurrent;

using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Phishing;

/// <summary>
/// Which mailboxes the actor may see and act on (a global admin every one, an entity admin those on their entities'
/// domains), and the deployment's own domains, for spotting mail sent as them.
/// </summary>
public sealed class PhishingScope(IAdminActor actor, IEntityRegistry entities)
{
    public async Task<Result<(MailboxScope Scope, IReadOnlySet<string> OwnDomains)>> ResolveAsync(CancellationToken cancellationToken)
    {
        Result admin = AdminAuthorization.RequireAdmin(actor.Current);
        if (!admin.IsSuccess)
        {
            return admin.Error;
        }

        Result<IReadOnlyList<Entity>> all = await entities.ListAsync(cancellationToken).ConfigureAwait(false);
        if (!all.IsSuccess)
        {
            return all.Error;
        }

        var own = all.Value.SelectMany(static e => e.Domains).Select(static d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (actor.Current.IsGlobal)
        {
            return (MailboxScope.All, own);
        }

        var managed = all.Value.Where(e => actor.Current.MayManage(e.Id)).SelectMany(static e => e.Domains).Select(static d => d.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (new MailboxScope(managed), own);
    }
}

/// <summary>
/// The list as last read, per scope, for <see cref="Lifetime"/>: reading it walks every mailbox, so moving between
/// pages or coming back to it does not. Memory only, never a record; an action that changes it clears it.
/// </summary>
public sealed class ReportedThreatsCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, ReportedThreats> _held = new(StringComparer.Ordinal);

    public ReportedThreats? Get(MailboxScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return _held.TryGetValue(scope.Key, out ReportedThreats? held) && held.ReadAt is { } at && time.GetUtcNow() - at < Lifetime ? held : null;
    }

    public void Put(MailboxScope scope, ReportedThreats reports)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _held[scope.Key] = reports;
    }

    public void Clear() => _held.Clear();
}

/// <summary>
/// The console's phishing report list (ADR 0010 D6): global admins see every mailbox's, entity admins their entities'.
/// Mail sent as one of the deployment's own domains that failed DMARC is flagged. Each look is audited: the list shows
/// subjects from other people's mailboxes.
/// </summary>
public sealed class ListReportedThreats(IAdminActor actor, PhishingScope scopes, IReportedThreats reports, ReportedThreatsCache cache, TimeProvider time, IAuditLog audit)
{
    /// <summary>How many reports are read at most.</summary>
    public const int Limit = 500;

    public async Task<Result<ReportedThreats>> ExecuteAsync(bool refresh, CancellationToken cancellationToken)
    {
        var resolved = await scopes.ResolveAsync(cancellationToken).ConfigureAwait(false);
        if (!resolved.IsSuccess)
        {
            return resolved.Error;
        }

        (MailboxScope scope, IReadOnlySet<string> own) = resolved.Value;
        ReportedThreats? list = refresh ? null : cache.Get(scope);
        if (list is null)
        {
            Result<ReportedThreats> read = await reports.ListAsync(scope, Limit, cancellationToken).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                return read.Error;
            }

            list = read.Value with
            {
                Reports = [.. read.Value.Reports.Select(r => r with { ImpersonatesOwnDomain = Impersonates(r, own) })],
                ReadAt = time.GetUtcNow(),
            };
            cache.Put(scope, list);
        }

        audit.Record(new AuditEvent("phishing.viewed", actor.Current.UserId, true)
        {
            Details = new Dictionary<string, string?> { ["scope"] = scope.IsAll ? "all" : scope.Key, ["reports"] = list.Reports.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        return list;
    }

    /// <summary>From one of <paramref name="own"/> domains (or a subdomain) with a recorded DMARC result that is not a pass.</summary>
    public static bool Impersonates(ReportedThreat report, IReadOnlySet<string> own)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(own);
        // No recorded result is not a failure: mail between your own mailboxes carries no Authentication-Results.
        return report.FromDomain is { } domain && SenderDomains.WithinAny(domain, own) && report.Dmarc is { } dmarc && dmarc != "pass";
    }
}

/// <summary>One reported message for an admin to judge, or its original to download; both audited.</summary>
public sealed class GetReportedMessage(IAdminActor actor, PhishingScope scopes, IReportedThreats reports, IAuditLog audit)
{
    public async Task<Result<ReportedMessage>> ExecuteAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        Result allowed = await AllowedAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (!allowed.IsSuccess)
        {
            return allowed.Error;
        }

        Result<ReportedMessage> message = await reports.GetAsync(mailbox, id, cancellationToken).ConfigureAwait(false);
        Record("phishing.message-viewed", mailbox, id, message.IsSuccess);
        return message;
    }

    public async Task<Result<byte[]>> DownloadAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        Result allowed = await AllowedAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (!allowed.IsSuccess)
        {
            return allowed.Error;
        }

        Result<byte[]> raw = await reports.DownloadAsync(mailbox, id, cancellationToken).ConfigureAwait(false);
        Record("phishing.message-downloaded", mailbox, id, raw.IsSuccess);
        return raw;
    }

    private async Task<Result> AllowedAsync(string mailbox, CancellationToken cancellationToken)
    {
        var resolved = await scopes.ResolveAsync(cancellationToken).ConfigureAwait(false);
        if (!resolved.IsSuccess)
        {
            return resolved.Error;
        }

        return resolved.Value.Scope.Covers(mailbox) ? Result.Success() : Error.Forbidden("You do not manage that mailbox.");
    }

    private void Record(string action, string mailbox, string id, bool succeeded) =>
        audit.Record(new AuditEvent(action, actor.Current.UserId, succeeded)
        {
            Details = new Dictionary<string, string?> { ["mailbox"] = mailbox, ["messageId"] = id },
        });
}

/// <summary>
/// Finds the other copies of a reported message, or a sender domain's recent mail, in the mailboxes the actor may act
/// on, and moves them into Junk. The copies are found again when removing, so the move is exactly what the server
/// holds then, never a list the browser sent. Nothing is deleted and nothing is marked as a report.
/// </summary>
public sealed class RemoveCampaign(IAdminActor actor, PhishingScope scopes, IReportedThreats reports, ReportedThreatsCache cache, IAuditLog audit)
{
    public async Task<Result<CampaignCopies>> PreviewAsync(CampaignMatch match, CancellationToken cancellationToken)
    {
        Result valid = Validate(match);
        if (!valid.IsSuccess)
        {
            return valid.Error;
        }

        var resolved = await scopes.ResolveAsync(cancellationToken).ConfigureAwait(false);
        if (!resolved.IsSuccess)
        {
            return resolved.Error;
        }

        if (match.IsDomain && resolved.Value.OwnDomains.Any(o => SenderDomains.Within(match.FromDomain!, o) || SenderDomains.Within(o, match.FromDomain!)))
        {
            return Error.Validation(
                $"{match.FromDomain} is, or contains, one of your own mail domains: removing all its mail would take your own. Find a reported message's copies instead.",
                "domain");
        }

        return await reports.FindAsync(match, resolved.Value.Scope, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CampaignRemoval>> ExecuteAsync(CampaignMatch match, CancellationToken cancellationToken)
    {
        Result<CampaignCopies> found = await PreviewAsync(match, cancellationToken).ConfigureAwait(false);
        if (!found.IsSuccess)
        {
            return found.Error;
        }

        var movable = found.Value.Copies.Where(static c => c.Movable).ToList();
        Result<CampaignRemoval> moved = movable.Count == 0
            ? new CampaignRemoval(0, [])
            : await reports.MoveToJunkAsync(movable, cancellationToken).ConfigureAwait(false);
        cache.Clear();
        audit.Record(new AuditEvent("phishing.removed", actor.Current.UserId, moved.IsSuccess && moved.Value.Failed.Count == 0)
        {
            Details = new Dictionary<string, string?>
            {
                ["match"] = match.IsDomain ? $"domain {match.FromDomain}" : $"message-id {match.InternetMessageId}; from {match.FromAddress}",
                ["moved"] = moved.IsSuccess ? moved.Value.Moved.ToString(System.Globalization.CultureInfo.InvariantCulture) : "0",
                ["mailboxes"] = string.Join(", ", movable.Select(static c => c.Mailbox).Distinct(StringComparer.OrdinalIgnoreCase)),
                ["failed"] = moved.IsSuccess ? string.Join(", ", moved.Value.Failed) : moved.Error.Message,
            },
        });
        return moved;
    }

    internal static Result Validate(CampaignMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (match.IsDomain)
        {
            return MailDomain.TryParse(match.FromDomain, out _) ? Result.Success() : Error.Validation("That is not a domain name.", "domain");
        }

        return string.IsNullOrWhiteSpace(match.InternetMessageId) && (string.IsNullOrWhiteSpace(match.FromAddress) || string.IsNullOrWhiteSpace(match.Subject))
            ? Error.Validation("The message has neither a Message-ID nor a sender and subject to match its copies by.", "message")
            : Result.Success();
    }
}

/// <summary>
/// The mail server's refused sender domains (global admins: it applies to every mailbox). A block refuses, at SMTP,
/// unauthenticated mail whose envelope sender is the domain or a subdomain of it. The deployment's own domains, and
/// any domain containing or within one, cannot be blocked: that would refuse your own mail from outside.
/// </summary>
public sealed class BlockSenders(IAdminActor actor, IEntityRegistry entities, IBlockedSenders blocked, IAuditLog audit)
{
    public async Task<Result<IReadOnlyList<BlockedSender>>> ListAsync(CancellationToken cancellationToken)
    {
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        return allowed.IsSuccess ? await blocked.ListAsync(cancellationToken).ConfigureAwait(false) : allowed.Error;
    }

    public async Task<Result<string>> BlockAsync(string? domain, CancellationToken cancellationToken)
    {
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        if (!allowed.IsSuccess)
        {
            return allowed.Error;
        }

        if (!MailDomain.TryParse(domain, out MailDomain? parsed))
        {
            return Error.Validation("That is not a domain name.", "domain");
        }

        Result<IReadOnlyList<Entity>> all = await entities.ListAsync(cancellationToken).ConfigureAwait(false);
        if (!all.IsSuccess)
        {
            return all.Error;
        }

        var own = all.Value.SelectMany(static e => e.Domains).Select(static d => d.Name).ToList();
        if (own.Any(o => SenderDomains.Within(parsed.Name, o) || SenderDomains.Within(o, parsed.Name)))
        {
            return Error.Validation($"{parsed.Name} is, or contains, one of your own mail domains and cannot be blocked.", "domain");
        }

        Result done = await blocked.BlockAsync(parsed.Name, cancellationToken).ConfigureAwait(false);
        Record("phishing.sender-blocked", parsed.Name, done);
        return done.IsSuccess ? parsed.Name : done.Error!;
    }

    public async Task<Result> UnblockAsync(string? domain, CancellationToken cancellationToken)
    {
        Result allowed = AdminAuthorization.RequireGlobal(actor.Current);
        if (!allowed.IsSuccess)
        {
            return allowed;
        }

        if (!MailDomain.TryParse(domain, out MailDomain? parsed))
        {
            return Error.Validation("That is not a domain name.", "domain");
        }

        Result done = await blocked.UnblockAsync(parsed.Name, cancellationToken).ConfigureAwait(false);
        Record("phishing.sender-unblocked", parsed.Name, done);
        return done;
    }

    private void Record(string action, string domain, Result done) =>
        audit.Record(new AuditEvent(action, actor.Current.UserId, done.IsSuccess)
        {
            Details = new Dictionary<string, string?> { ["domain"] = domain, ["error"] = done.IsSuccess ? null : done.Error!.Message },
        });
}

/// <summary>Domain containment, label-wise: <c>mail.example.com</c> is within <c>example.com</c>; <c>badexample.com</c> is not.</summary>
public static class SenderDomains
{
    public static bool Within(string domain, string parent)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(parent);
        return string.Equals(domain, parent, StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith("." + parent, StringComparison.OrdinalIgnoreCase);
    }

    public static bool WithinAny(string domain, IEnumerable<string> parents) => parents.Any(p => Within(domain, p));
}
