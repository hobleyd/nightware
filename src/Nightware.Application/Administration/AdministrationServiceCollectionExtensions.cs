using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Nightware.Application.Administration.Admins;
using Nightware.Application.Administration.Entities;
using Nightware.Application.Administration.Groups;
using Nightware.Application.Administration.SharedMailboxes;
using Nightware.Application.Administration.Status;
using Nightware.Application.Administration.Users;

namespace Nightware.Application.Administration;

public static class AdministrationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the admin console's use cases (Phase 8). Called by the <c>Nightware.Admin</c> host only,
    /// never by <see cref="ApplicationServiceCollectionExtensions.AddApplication"/>: the Graph host has no
    /// administration surface (ADR 0002 D2). The host supplies <see cref="AdministrationOptions"/>,
    /// <see cref="IAdminActor"/> and the ports.
    /// </summary>
    public static IServiceCollection AddAdministrationUseCases(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddScoped<UserAccess>();
        services.TryAddScoped<DomainProvisioning>();
        services.TryAddScoped<DomainAliases>();
        services.TryAddScoped<ProvisioningPlanner>();
        services.TryAddScoped<CredentialIssuer>();
        services.TryAddScoped<DeletionGuard>();
        services.TryAddScoped<DnsTokenVault>();
        services.TryAddScoped<DnsHosts>();

        services.TryAddScoped<ListEntities>();
        services.TryAddScoped<Reports.ListMailReports>();
        services.TryAddScoped<GetEntity>();
        services.TryAddScoped<CreateEntity>();
        services.TryAddScoped<AddEntityDomain>();
        services.TryAddScoped<RemoveEntityDomain>();
        services.TryAddScoped<GetEntityDnsRecords>();
        services.TryAddScoped<SetDomainMailPolicy>();
        services.TryAddScoped<SetDomainCatchAll>();
        services.TryAddScoped<SetEntityDnsToken>();
        services.TryAddScoped<PlanDnsPublication>();
        services.TryAddScoped<RemoveDomainDnsRecords>();
        services.TryAddScoped<PublicAddresses>();
        services.TryAddScoped<AccessHistoryRecorder>();
        services.TryAddScoped<SuggestMailAuthentication>();
        services.TryAddScoped<PublishDnsRecords>();
        services.TryAddScoped<GetMtaStsCoverage>();
        services.TryAddScoped<AddDomainToMtaStsPolicy>();
        services.TryAddScoped<ListEntityAdmins>();
        services.TryAddScoped<GrantEntityAdmin>();
        services.TryAddScoped<RevokeEntityAdmin>();

        services.TryAddScoped<ListGlobalAdmins>();
        services.TryAddScoped<SetGlobalAdmin>();
        services.TryAddScoped<PreferOwnPasskey>();

        services.TryAddScoped<ListUsers>();
        services.TryAddScoped<GetUser>();
        services.TryAddScoped<FindUsers>();
        services.TryAddScoped<GetAttention>();
        services.TryAddScoped<PlanUserProvisioning>();
        services.TryAddScoped<ApplyUserProvisioning>();
        services.TryAddScoped<RepairUser>();
        services.TryAddScoped<SetUserAliases>();
        services.TryAddScoped<SetUserProfile>();
        services.TryAddScoped<SetUserManager>();
        services.TryAddScoped<VerifyUserEmail>();
        services.TryAddScoped<Subscriptions.ListUserSubscriptions>();
        services.TryAddScoped<Subscriptions.ListAllSubscriptions>();
        services.TryAddScoped<Subscriptions.RemoveSubscription>();
        services.TryAddScoped<AutoReplies.MailboxAutoReplies>();
        services.TryAddScoped<ResetUserCredential>();
        services.TryAddScoped<OffboardUser>();
        services.TryAddScoped<ReinstateUser>();
        services.TryAddScoped<GetDeletionPreview>();
        services.TryAddScoped<DeleteUserMail>();
        services.TryAddScoped<DeleteUserGroupwareData>();

        services.TryAddScoped<GroupSync>();
        services.TryAddScoped<GroupAccess>();
        services.TryAddScoped<ListGroups>();
        services.TryAddScoped<GetGroup>();
        services.TryAddScoped<ListUserGroups>();
        services.TryAddScoped<CreateGroup>();
        services.TryAddScoped<UpdateGroup>();
        services.TryAddScoped<AddGroupMember>();
        services.TryAddScoped<RemoveGroupMember>();
        services.TryAddScoped<RepairGroup>();
        services.TryAddScoped<DeleteGroup>();
        services.TryAddScoped<DeleteTeamFolder>();

        services.TryAddScoped<SharedMailboxSync>();
        services.TryAddScoped<SharedMailboxAccess>();
        services.TryAddScoped<ListSharedMailboxes>();
        services.TryAddScoped<GetSharedMailbox>();
        services.TryAddScoped<ListUserSharedMailboxes>();
        services.TryAddScoped<CreateSharedMailbox>();
        services.TryAddScoped<UpdateSharedMailbox>();
        services.TryAddScoped<AddSharedMailboxMember>();
        services.TryAddScoped<RemoveSharedMailboxMember>();
        services.TryAddScoped<RepairSharedMailbox>();
        services.TryAddScoped<DeleteSharedMailbox>();

        services.TryAddScoped<GetSystemStatus>();

        services.TryAddScoped<Ai.GetAiSettings>();
        services.TryAddScoped<Ai.ApplyAiSettings>();
        services.TryAddScoped<Ai.ClassifyInboundMessage>();
        services.TryAddScoped<Ai.KeepJunkFiling>();
        services.TryAddScoped<Ai.ListAiModels>();
        services.TryAddScoped<Ai.TestAiService>();
        services.TryAddScoped<Phishing.PhishingScope>();
        services.TryAddSingleton<Phishing.ReportedThreatsCache>();
        services.TryAddScoped<Phishing.ReadReportedThreats>();
        services.TryAddScoped<Phishing.ListReportedThreats>();
        services.TryAddScoped<Phishing.GetReportedMessage>();
        services.TryAddScoped<Phishing.RemoveCampaign>();
        services.TryAddScoped<Phishing.BlockSenders>();
        return services;
    }
}
