using Nightware.Application.Administration;
using Nightware.Application.Administration.Entities;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class DomainAliasesTests
{
    private static readonly MailDomain Org = AdminTestBed.Domain("acme.org");

    private readonly AdminTestBed _bed = new();

    private static CancellationToken Ct => AdminTestBed.Ct;

    private void Members(params IdentityAccount[] members) =>
        _bed.Entities.ListMembersAsync(AdminTestBed.Acme, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IdentityAccount>>.Success(members));

    private static bool Is(IReadOnlyList<MailAddress> aliases, params string[] expected) =>
        aliases.Select(static a => a.Value).SequenceEqual(expected);

    [Fact]
    public async Task Each_user_gets_their_local_part_on_the_domain_in_keycloak_and_on_their_mailbox()
    {
        Members(new IdentityAccount("u-1", "ann", "ann@acme.example", true) { Aliases = ["a@acme.example"] });
        _bed.AddMailbox("ann@acme.example", "m-ann");

        DomainAliasResult result = await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct);

        result.Added.ShouldBe(["ann@acme.org"]);
        result.Skipped.ShouldBeEmpty();
        await _bed.Identities.Received(1).SetAliasesAsync("u-1", Arg.Is<IReadOnlyList<MailAddress>>(a => Is(a, "a@acme.example", "ann@acme.org")), Arg.Any<CancellationToken>());
        await _bed.Mail.Received(1).SetAliasesAsync("m-ann", Arg.Is<IReadOnlyList<MailAddress>>(a => Is(a, "a@acme.example", "ann@acme.org")), Arg.Any<CancellationToken>());
        AuditEvent audited = _bed.Audit.Single("user.aliases.set");
        audited.Succeeded.ShouldBeTrue();
        audited.TargetUserId.ShouldBe("u-1");
        audited.Details!["reason"].ShouldBe("entity.domain.added");
    }

    [Fact]
    public async Task Users_already_on_the_domain_are_left_alone()
    {
        Members(
            new IdentityAccount("u-1", "ann", "ann@acme.org", true),
            new IdentityAccount("u-2", "bob", "bob@acme.example", true) { Aliases = ["robert@acme.org"] });

        DomainAliasResult result = await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct);

        result.Added.ShouldBeEmpty();
        result.Skipped.ShouldBeEmpty();
        await _bed.Identities.DidNotReceiveWithAnyArgs().SetAliasesAsync(default!, default!, Ct);
        await _bed.Mail.DidNotReceiveWithAnyArgs().SetAliasesAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task An_address_someone_else_holds_is_skipped_not_taken()
    {
        Members(
            new IdentityAccount("u-1", "ann", "ann@acme.example", true),
            new IdentityAccount("u-2", "bob", "bob@acme.example", true),
            new IdentityAccount("u-3", "postmaster", "postmaster@acme.example", true));
        _bed.AddUser("u-9", "ann2", "ann@acme.org");
        _bed.AddMailbox("bob@acme.org", "m-list", individual: false);

        DomainAliasResult result = await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct);

        result.Added.ShouldBeEmpty();
        result.Skipped.Count.ShouldBe(3);
        result.Skipped[0].ShouldContain("Keycloak user ann2");
        result.Skipped[1].ShouldContain("held by bob@acme.org");
        result.Skipped[2].ShouldContain("reserved");
        await _bed.Identities.DidNotReceiveWithAnyArgs().SetAliasesAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_privileged_mailbox_is_not_changed()
    {
        Members(new IdentityAccount("u-1", "svc", "svc@acme.example", true));
        _bed.Mail.FindByAddressAsync("svc@acme.example", Arg.Any<CancellationToken>()).Returns(new MailAccount("m-svc", "svc@acme.example", true) { IsPrivileged = true });

        DomainAliasResult result = await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct);

        result.Skipped.ShouldHaveSingleItem().ShouldContain("not one the console manages");
        await _bed.Identities.DidNotReceiveWithAnyArgs().SetAliasesAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_global_admins_mailbox_is_changed()
    {
        Members(new IdentityAccount("u-1", "ann", "ann@acme.example", true));
        _bed.Mail.FindByAddressAsync("ann@acme.example", Arg.Any<CancellationToken>()).Returns(new MailAccount("m-ann", "ann@acme.example", true) { IsPrivileged = true, IsAdministrator = true });

        (await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct)).Added.ShouldBe(["ann@acme.org"]);
        await _bed.Mail.Received(1).SetAliasesAsync("m-ann", Arg.Any<IReadOnlyList<MailAddress>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_user_without_a_mailbox_gets_the_alias_in_keycloak_only()
    {
        Members(new IdentityAccount("u-1", "ann", "ann@acme.example", true));

        (await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct)).Added.ShouldBe(["ann@acme.org"]);
        await _bed.Identities.Received(1).SetAliasesAsync("u-1", Arg.Any<IReadOnlyList<MailAddress>>(), Arg.Any<CancellationToken>());
        await _bed.Mail.DidNotReceiveWithAnyArgs().SetAliasesAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_refused_write_is_reported_and_audited_as_failed()
    {
        Members(new IdentityAccount("u-1", "ann", "ann@acme.example", true));
        _bed.AddMailbox("ann@acme.example", "m-ann");
        _bed.Mail.SetAliasesAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));

        DomainAliasResult result = await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct);

        result.Added.ShouldBeEmpty();
        result.Skipped.ShouldHaveSingleItem().ShouldBe("ann@acme.org (down)");
        _bed.Audit.Single("user.aliases.set").Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task Unreadable_members_are_reported()
    {
        _bed.Entities.ListMembersAsync(AdminTestBed.Acme, Arg.Any<CancellationToken>()).Returns(Error.BackendUnavailable("keycloak down"));

        (await _bed.DomainAliases().EnsureAsync(AdminTestBed.Acme, Org, Ct)).Skipped.ShouldHaveSingleItem().ShouldContain("keycloak down");
    }

    [Fact]
    public async Task Adding_a_served_domain_gives_the_entitys_users_aliases()
    {
        _bed.Entities.AddDomainAsync(AdminTestBed.Acme, Org, Arg.Any<CancellationToken>()).Returns(AdminTestBed.AcmeEntity);
        _bed.MailDomains.FindAsync(Org, Arg.Any<CancellationToken>()).Returns(new MailDomainInfo("d2", Org, true));
        Members(new IdentityAccount("u-1", "ann", "ann@acme.example", true));

        DomainStatus status = (await new AddEntityDomain(_bed.Actor, _bed.Entities, _bed.DomainProvisioning(), _bed.DomainAliases(), _bed.Audit).ExecuteAsync(AdminTestBed.Acme, "acme.org", Ct)).Value;

        status.Aliases.Added.ShouldBe(["ann@acme.org"]);
    }

    [Fact]
    public async Task A_domain_the_mail_server_does_not_serve_gives_no_aliases()
    {
        _bed.Entities.AddDomainAsync(AdminTestBed.Acme, Org, Arg.Any<CancellationToken>()).Returns(AdminTestBed.AcmeEntity);
        _bed.MailDomains.FindAsync(Org, Arg.Any<CancellationToken>()).Returns(Error.NotFound("no domain"));
        _bed.MailDomains.CreateAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));
        Members(new IdentityAccount("u-1", "ann", "ann@acme.example", true));

        DomainStatus status = (await new AddEntityDomain(_bed.Actor, _bed.Entities, _bed.DomainProvisioning(), _bed.DomainAliases(), _bed.Audit).ExecuteAsync(AdminTestBed.Acme, "acme.org", Ct)).Value;

        status.Mail.State.ShouldNotBe(LinkState.Linked);
        status.Aliases.ShouldBeSameAs(DomainAliasResult.None);
        await _bed.Identities.DidNotReceiveWithAnyArgs().SetAliasesAsync(default!, default!, Ct);
    }
}
