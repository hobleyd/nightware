using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Administration.Entities;

/// <summary>
/// Gives every user of an entity the address <c>&lt;their local part&gt;@&lt;domain&gt;</c> as an alias, in Keycloak and
/// on their mailbox, so a domain added to an entity reaches its existing users. Idempotent: a user whose primary
/// address or an alias is already on the domain is left alone, so running it again only fills gaps. An address that
/// is someone else's (a user, mailbox or list), reserved, or on an account the console never manages is skipped and
/// reported, never taken.
/// </summary>
public sealed class DomainAliases(IAdminActor actor, IEntityRegistry entities, IIdentityAccounts identities, IMailAccounts mail, AdministrationOptions options, IAuditLog audit)
{
    public async Task<DomainAliasResult> EnsureAsync(string entityId, MailDomain domain, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(domain);
        Result<IReadOnlyList<IdentityAccount>> members = await entities.ListMembersAsync(entityId, cancellationToken).ConfigureAwait(false);
        if (!members.IsSuccess)
        {
            return new DomainAliasResult([], [$"The entity's users could not be read ({members.Error!.Message})."]);
        }

        var added = new List<string>();
        var skipped = new List<string>();
        foreach (IdentityAccount member in members.Value)
        {
            if (!MailAddress.TryParse(member.Email, out MailAddress? primary) || primary.Domain == domain)
            {
                continue;
            }

            List<MailAddress> aliases = [.. member.Aliases.Select(Parse).OfType<MailAddress>()];
            if (aliases.Any(a => a.Domain == domain) || !MailAddress.TryCreate(primary.LocalPart, domain, out MailAddress? alias))
            {
                continue;
            }

            string? refusal = await RefusalAsync(member, primary, alias, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                skipped.Add($"{alias} ({refusal})");
                continue;
            }

            Result<MailAccount> mailbox = await mail.FindByAddressAsync(member.Email, cancellationToken).ConfigureAwait(false);
            if (mailbox.IsSuccess && !Manageable(mailbox.Value, primary))
            {
                skipped.Add($"{alias} ({member.Email}'s mailbox is not one the console manages)");
                continue;
            }

            aliases.Add(alias);
            Result result = await identities.SetAliasesAsync(member.Id, aliases, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess && mailbox.IsSuccess)
            {
                result = await mail.SetAliasesAsync(mailbox.Value.Id, aliases, cancellationToken).ConfigureAwait(false);
            }

            audit.Record(new AuditEvent("user.aliases.set", actor.Current.UserId, result.IsSuccess)
            {
                TargetUserId = member.Id,
                EntityId = entityId,
                Details = new Dictionary<string, string?>
                {
                    ["aliases"] = string.Join(',', aliases.Select(static a => a.Value)),
                    ["reason"] = "entity.domain.added",
                    ["domain"] = domain.Name,
                },
            });
            if (result.IsSuccess)
            {
                added.Add(alias.Value);
            }
            else
            {
                skipped.Add($"{alias} ({result.Error!.Message})");
            }
        }

        return new DomainAliasResult(added, skipped);
    }

    /// <summary>Why <paramref name="alias"/> cannot be <paramref name="member"/>'s (whose address is <paramref name="primary"/>), or null when it can.</summary>
    private async Task<string?> RefusalAsync(IdentityAccount member, MailAddress primary, MailAddress alias, CancellationToken cancellationToken)
    {
        if (!AdminAuthorization.RequireNotReserved(alias, options).IsSuccess)
        {
            return "a reserved system address";
        }

        Result<IdentityAccount> owner = await identities.FindByEmailAsync(alias.Value, cancellationToken).ConfigureAwait(false);
        if (owner.IsSuccess && owner.Value.Id != member.Id)
        {
            return $"the address of Keycloak user {owner.Value.Username}";
        }

        Result<MailAccount> holder = await mail.FindByAddressAsync(alias.Value, cancellationToken).ConfigureAwait(false);
        return holder.IsSuccess && !primary.Matches(holder.Value.Address)
            ? $"held by {holder.Value.Address}"
            : null;
    }

    /// <summary>The person's own mailbox, and one whose aliases the console may change.</summary>
    private static bool Manageable(MailAccount account, MailAddress primary) =>
        account.IsIndividual
        && !account.IsSharedMailbox
        && (!account.IsPrivileged || account.IsAdministrator)
        && primary.Matches(account.Address);

    private static MailAddress? Parse(string value) => MailAddress.TryParse(value, out MailAddress? parsed) ? parsed : null;
}
