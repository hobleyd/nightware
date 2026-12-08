using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class KeepJunkFilingTests
{
    private readonly IMailAi _mail = Substitute.For<IMailAi>();
    private readonly IMailboxJunkFiling _filing = Substitute.For<IMailboxJunkFiling>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private KeepJunkFiling Keep => new(_mail, _filing);

    [Fact]
    public async Task While_the_hook_is_on_every_mailbox_is_checked()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook));
        _filing.EnsureAllAsync(Ct).Returns(new JunkFilingReport(3, [], []) { Written = 1 });

        JunkFilingReport? report = (await Keep.ExecuteAsync(Ct)).Value;

        report!.Written.ShouldBe(1);
    }

    [Theory]
    [InlineData(MailAiMode.Off)]
    [InlineData(MailAiMode.Native)]
    public async Task Without_the_hook_nothing_is_written(MailAiMode mode)
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(mode == MailAiMode.Native, mode));

        (await Keep.ExecuteAsync(Ct)).Value.ShouldBeNull();
        await _filing.DidNotReceiveWithAnyArgs().EnsureAllAsync(Ct);
    }

    [Fact]
    public async Task Failures_are_passed_on()
    {
        _mail.GetAsync(Ct).Returns(Error.BackendUnavailable("down"));
        (await Keep.ExecuteAsync(Ct)).Error!.Kind.ShouldBe(ErrorKind.BackendUnavailable);

        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook));
        _filing.EnsureAllAsync(Ct).Returns(Error.Forbidden("no"));
        (await Keep.ExecuteAsync(Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
    }
}
