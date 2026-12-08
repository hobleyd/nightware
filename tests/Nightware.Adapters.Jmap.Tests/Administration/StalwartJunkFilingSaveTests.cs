using System.Text;

using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Core.Session;
using Nightware.Adapters.Jmap.Mail.Rules;
using Nightware.Adapters.Jmap.Tests.Mail.Write.Support;
using Nightware.Domain.Kernel;
using Nightware.Domain.MailboxSettings;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace Nightware.Adapters.Jmap.Tests.Administration;

/// <summary>What the junk sweep writes into one mailbox: the junk test, and the automatic reply that was already in force.</summary>
public sealed class StalwartJunkFilingSaveTests : IAsyncLifetime
{
    private static readonly MailboxRef Alice = new("alice@nightware.localhost");

    private readonly FakeJmapServer _jmap = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _jmap.OnFixture("Mailbox/get", "mailbox-get.json");
        _jmap.On("SieveScript/validate", """{"accountId":"c","error":null}""");
        _jmap.On("SieveScript/set", """{"accountId":"c","oldState":"1","newState":"2","created":{"script":{"id":"s9","blobId":"U1","isActive":true}},"updated":{"s9":null}}""");
        _jmap.StubUpload("U1", "application/sieve", 100);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _jmap.DisposeAsync();

    private async Task<Result> SweepOneAsync()
    {
        JmapAccount account = (await _jmap.Client().ResolveAccountAsync(Alice, Ct)).Value;
        var sieve = new NightwareSieve(_jmap.Client(), _jmap.Blobs());
        LoadedFilter loaded = (await sieve.LoadAsync(account, Ct)).Value;
        return await StalwartJunkFiling.SaveAsync(_jmap.Client(), sieve, account, loaded, Ct);
    }

    private string Uploaded() => Encoding.UTF8.GetString(_jmap.UploadedBody());

    [Fact]
    public async Task A_mailbox_without_the_script_gets_it_with_the_junk_test_and_keeps_its_vacation_reply()
    {
        _jmap.On("SieveScript/get", """{"accountId":"c","state":"1","list":[],"notFound":[]}""");
        _jmap.On("VacationResponse/get", """{"accountId":"c","state":"1","list":[{"id":"singleton","isEnabled":true,"htmlBody":"<p>Away until Monday</p>"}],"notFound":[]}""");

        (await SweepOneAsync()).IsSuccess.ShouldBeTrue();

        string script = Uploaded();
        script.ShouldContain("if header :contains \"X-Nightware-AI\" \"junk=yes\"");
        script.ShouldContain("fileinto :mailboxid \"c\"");
        script.ShouldContain("Away until Monday");
        _jmap.Single("SieveScript/set")["onSuccessActivateScript"]!.GetValue<string>().ShouldBe("#script");
    }

    [Fact]
    public async Task An_active_script_is_rewritten_from_its_own_state_without_asking_for_the_vacation()
    {
        var reply = new AutoReplySetting(AutoReplyStatus.AlwaysEnabled) { ExternalReplyMessage = "Kept reply" };
        _jmap.On("SieveScript/get", """{"accountId":"c","state":"1","list":[{"id":"s9","name":"nightware-rules","blobId":"B1","isActive":true}],"notFound":[]}""");
        _jmap.Host.Server.Given(Request.Create().WithPath("/jmap/download/c/B1/nightware-rules").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/sieve").WithBody(SieveScriptWriter.Write(new FilterState([], reply), null)));

        (await SweepOneAsync()).IsSuccess.ShouldBeTrue();

        Uploaded().ShouldContain("Kept reply");
        Uploaded().ShouldContain("X-Nightware-AI");
        _jmap.Calls().ShouldNotContain(c => c.Method == "VacationResponse/get");
    }
}
