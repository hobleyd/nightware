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
        html.ShouldContain("needs an Enterprise licence");
        html.ShouldContain("The mail server&#x27;s built-in spam filter only");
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

        html.ShouldContain("Stalwart&#x27;s own AI stage");
        html.ShouldContain("claude-haiku-5-5");
        html.ShouldContain("API key stored");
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

    [Fact]
    public async Task The_page_runs_its_own_script_only_and_lays_out_service_mail_and_recordings_as_equals()
    {
        using HttpResponseMessage page = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetAsync("/ai", Ct);
        string html = await page.Content.ReadAsStringAsync(Ct);

        string policy = page.Headers.GetValues("Content-Security-Policy").Single();
        policy.ShouldContain("script-src 'self'");
        policy.ShouldContain("connect-src 'self'");
        policy.ShouldNotContain("unsafe-inline");
        html.ShouldContain("src=\"/js/ai-settings.js");
        html.IndexOf("<h2>AI service</h2>", StringComparison.Ordinal).ShouldBeLessThan(html.IndexOf("<h2>Mail</h2>", StringComparison.Ordinal));
        html.IndexOf("<h2>Mail</h2>", StringComparison.Ordinal).ShouldBeLessThan(html.IndexOf("<h2>Call recordings (Nextcloud)</h2>", StringComparison.Ordinal));
        html.ShouldContain("Classify inbound mail with");
        html.ShouldContain("Not used yet");
    }

    [Fact]
    public async Task Models_are_listed_for_the_script_as_json_and_without_it_as_a_list_on_the_page()
    {
        _host.ModelCatalog.ListAsync(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), null, Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<string>>.Success(["gemma4:26b", "qwen3.8:27b-mlx"]));
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);
        var fields = new Dictionary<string, string> { ["Form.Kind"] = "ollama", ["Form.Url"] = "http://host.docker.internal:11434", ["Form.Model"] = "llama-old" };

        using HttpResponseMessage page = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models", fields);
        string html = await page.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("<select name=\"Form.Model\"");
        html.ShouldContain("<option value=\"qwen3.8:27b-mlx\">");
        html.ShouldContain("<option value=\"llama-old\" selected=\"selected\">");

        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using HttpResponseMessage json = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models", fields);
        (await json.Content.ReadAsStringAsync(Ct)).ShouldBe("""{"models":["gemma4:26b","qwen3.8:27b-mlx"]}""");

        _host.ModelCatalog.ListAsync(default, default, default, Ct).ReturnsForAnyArgs(Error.Validation("The console cannot reach it.", "url"));
        using HttpResponseMessage failed = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models", fields);
        (await failed.Content.ReadAsStringAsync(Ct)).ShouldBe("""{"error":"The console cannot reach it."}""");
    }

    [Fact]
    public async Task Entity_admins_cannot_ask_for_models()
    {
        HttpClient client = _host.ClientAs(ConsoleHost.EntityAdmin);
        using HttpResponseMessage page = await client.GetAsync("/ai", Ct);
        page.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await _host.ModelCatalog.DidNotReceiveWithAnyArgs().ListAsync(default, default, default, Ct);
    }

    [Fact]
    public async Task Laya_mlx_hides_the_model_and_applies_without_one()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);
        var fields = new Dictionary<string, string>(Fields) { ["Form.Kind"] = "typesafe", ["Form.Url"] = "http://host.docker.internal:8766", ["Form.Model"] = "", ["Form.SummariesOn"] = "false" };

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", fields);

        done.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        await _host.MailAi.Received(1).UseHookAsync(Arg.Any<MailAiHook>(), Arg.Any<CancellationToken>());

        _host.MailAi.GetAsync(Arg.Any<CancellationToken>()).Returns(new MailAiState(false, MailAiMode.Off));
        using HttpResponseMessage failed = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(fields) { ["Form.RejectAbove"] = "high" });
        string html = await failed.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("<div id=\"model-row\" hidden=\"hidden\">");
        html.ShouldContain("<p id=\"typesafe-note\" class=\"hint\">");
    }

    [Fact]
    public async Task A_service_nothing_uses_is_said_not_to_be_saved()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply",
            new Dictionary<string, string>(Fields) { ["Form.SpamOn"] = "false", ["Form.SummariesOn"] = "false" });

        string after = await client.GetStringAsync(done.Headers.Location!.OriginalString, Ct);
        after.ShouldContain("so it was not saved");
        after.ShouldContain("built-in spam filter only");
    }

    [Theory]
    [InlineData(MailAiMode.Off, false, "The mail server's built-in spam filter only")]
    [InlineData(MailAiMode.Hook, false, "The mail server's built-in spam filter, plus Ollama gemma4:26b at http://host.docker.internal:11434 through Nightware's classifier")]
    [InlineData(MailAiMode.Native, false, "The mail server's built-in spam filter, plus Ollama gemma4:26b at http://host.docker.internal:11434 through Stalwart's own AI stage")]
    [InlineData(MailAiMode.Hook, true, "The mail server's built-in spam filter, plus an AI service whose settings this console can no longer read")]
    public void The_mail_line_says_what_reads_inbound_mail(MailAiMode mode, bool unreadable, string expected) =>
        IndexModel.MailStatus(new MailAiView(false, mode)
        {
            Endpoint = mode == MailAiMode.Off ? null : new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "gemma4:26b"),
            HookUnreadable = unreadable,
        }).ShouldBe(expected);

    [Fact]
    public void Laya_mlx_is_named_without_a_model()
    {
        IndexModel.ServiceName(new AiEndpoint(AiProviderKind.TypeSafe, new Uri("http://host.docker.internal:8766/"), "")).ShouldBe("laya-mlx / TypeSafe at http://host.docker.internal:8766");
        IndexModel.AllowOwnScript("default-src 'none'; style-src 'self'").ShouldBe("default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'");
    }
}
