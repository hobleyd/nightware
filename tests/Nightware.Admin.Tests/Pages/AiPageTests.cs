using System.Net;

using Nightware.Admin.Pages.Ai;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Admin.Tests.Pages;

public sealed class AiPageTests : IAsyncDisposable
{
    private readonly ConsoleHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private static readonly Dictionary<string, string> Fields = new()
    {
        ["Form.Kind"] = "ollama",
        ["Form.Url"] = "http://host.docker.internal:11434",
        ["Form.Model"] = "gemma4:26b",
        ["apiKey"] = "",
        ["Form.SpamOn"] = "true",
        ["Form.RejectAbove"] = "0.9",
        ["Form.TranscriptionUrl"] = "http://speaches:8000/v1",
        ["Form.TranscriptionModel"] = "Systran/faster-whisper-small",
        ["Form.SummariesOn"] = "true",
    };

    private void Writable()
    {
        _host.MailAi.UseHookAsync(default!, default).ReturnsForAnyArgs(Result.Success());
        _host.MailAi.TurnOffAsync(Arg.Any<CancellationToken>()).Returns(Result.Success());
        _host.GroupwareAi.ApplyAsync(default!, default).ReturnsForAnyArgs(Result.Success());
        _host.GroupwareAi.TurnOffAsync(Arg.Any<CancellationToken>()).Returns(Result.Success());
    }

    [Fact]
    public async Task The_page_is_for_global_admins_and_is_in_their_menu()
    {
        using HttpResponseMessage denied = await _host.ClientAs(ConsoleHost.EntityAdmin).GetAsync("/ai", Ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/ai", Ct);
        html.ShouldContain("<h1>AI services</h1>");
        html.ShouldContain("href=\"/ai\"");
        html.ShouldContain("no Enterprise licence");
    }

    [Fact]
    public async Task Both_backends_are_shown_without_any_key()
    {
        _host.MailAi.GetAsync(Arg.Any<CancellationToken>()).Returns(new MailAiState(true, MailAiMode.Native)
        {
            NativeEndpoint = new AiEndpoint(AiProviderKind.Anthropic, null, "claude-haiku-5-5"),
            NativeHasApiKey = true,
        });
        _host.GroupwareAi.GetAsync(Arg.Any<CancellationToken>()).Returns(new GroupwareAiState(true)
        {
            Transcription = new AiTranscription(new Uri("http://speaches:8000/v1"), "Systran/faster-whisper-small"),
            TranscriptsOn = true,
            HasTranscriptionApiKey = true,
        });

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/ai", Ct);

        html.ShouldContain("Stalwart AI stage");
        html.ShouldContain("claude-haiku-5-5");
        html.ShouldContain("key set");
        html.ShouldContain("Systran/faster-whisper-small");
        html.ShouldContain("Shadow mode");
        html.ShouldNotContain("name=\"apiKey\" value");
    }

    [Fact]
    public async Task Applying_writes_both_backends_and_says_what_each_now_does()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", Fields);

        done.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        await _host.MailAi.Received(1).UseHookAsync(Arg.Any<MailAiHook>(), Arg.Any<CancellationToken>());
        await _host.GroupwareAi.Received(1).ApplyAsync(Arg.Is<GroupwareAiChange>(c => c.SummaryModel == "gemma4:26b"), Arg.Any<CancellationToken>());
        string after = await client.GetStringAsync(done.Headers.Location!.OriginalString, Ct);
        after.ShouldContain("Nightware&#x27;s classifier");
        after.ShouldContain("0.9 confidence");
    }

    [Fact]
    public async Task A_failed_backend_is_named_and_the_form_keeps_its_fields_but_not_the_key()
    {
        Writable();
        _host.GroupwareAi.ApplyAsync(default!, Ct).ReturnsForAnyArgs(Result.Failure(Error.BackendUnavailable("Nextcloud timed out.")));
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["apiKey"] = "sk-secret" });

        done.StatusCode.ShouldBe(HttpStatusCode.OK);
        string html = await done.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("Nextcloud: Nextcloud timed out.");
        html.ShouldContain("gemma4:26b");
        html.ShouldNotContain("sk-secret");
    }

    [Fact]
    public async Task A_bad_threshold_or_kind_is_shown_without_writing()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage bad = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["Form.RejectAbove"] = "high" });
        (await bad.Content.ReadAsStringAsync(Ct)).ShouldContain("refusal threshold");

        using HttpResponseMessage kind = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["Form.Kind"] = "skynet" });
        (await kind.Content.ReadAsStringAsync(Ct)).ShouldContain("Choose the kind");

        await _host.MailAi.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public async Task Turning_off_needs_the_box_ticked()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage unticked = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=TurnOff", new Dictionary<string, string>());
        (await unticked.Content.ReadAsStringAsync(Ct)).ShouldContain("Tick the box");
        await _host.MailAi.DidNotReceive().TurnOffAsync(Arg.Any<CancellationToken>());

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=TurnOff", new Dictionary<string, string> { ["confirm"] = "true" });
        done.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        await _host.MailAi.Received(1).TurnOffAsync(Arg.Any<CancellationToken>());
        await _host.GroupwareAi.Received(1).TurnOffAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void The_notice_says_when_the_native_stage_did_not_run()
    {
        var input = new AiSettingsInput { SpamOn = true };
        IndexModel.AppliedNotice(input, new AiApplyOutcome(Result.Success(), Result.Success(), MailAiMode.Native) { Probe = new MailAiProbe(false, null, null) })
            .ShouldContain("did not run on a test message");
        IndexModel.AppliedNotice(input with { Scoring = MailAiScoring.Shadow }, new AiApplyOutcome(Result.Success(), Result.Success(), MailAiMode.Native) { Probe = new MailAiProbe(true, "run", "legitimate") })
            .ShouldContain("without scoring");
    }

    [Fact]
    public void The_form_starts_from_what_the_backends_hold()
    {
        var overview = new AiOverview(
            new MailAiView(false, MailAiMode.Hook) { Endpoint = new AiEndpoint(AiProviderKind.TypeSafe, new Uri("http://host.docker.internal:8766"), "aac6fef/laya-mlx"), RejectAbove = null },
            new GroupwareAiState(false));

        AiForm form = AiForm.From(overview);

        form.Kind.ShouldBe("typesafe");
        form.Url.ShouldBe("http://host.docker.internal:8766");
        form.SpamOn.ShouldBeTrue();
        form.RejectAbove.ShouldBeNull();
        form.TranscriptionUrl.ShouldBeNull();
    }

    [Fact]
    public void A_new_form_does_not_refuse_mail()
    {
        new AiForm().RejectAbove.ShouldBeNull();
        AiForm.From(new AiOverview(new MailAiView(false, MailAiMode.Off), new GroupwareAiState(false))).RejectAbove.ShouldBeNull();
    }
}
