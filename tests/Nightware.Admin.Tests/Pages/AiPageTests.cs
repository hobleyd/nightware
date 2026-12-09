using System.Net;

using Nightware.Admin.Pages.Ai;
using Nightware.Admin.Tests.Support;
using Nightware.Application.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

using Microsoft.Extensions.DependencyInjection;

namespace Nightware.Admin.Tests.Pages;

public sealed class AiPageTests : IAsyncDisposable
{
    private static readonly AiEndpoint Gemma = new(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "gemma4:26b");
    private static readonly AiEndpoint Laya = new(AiProviderKind.TypeSafe, new Uri("http://host.docker.internal:8766"), "");

    private readonly ConsoleHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private static readonly Dictionary<string, string> Fields = new()
    {
        ["Form.Mail"] = "llm",
        ["Form.LlmKind"] = "ollama",
        ["Form.LlmUrl"] = "http://host.docker.internal:11434",
        ["Form.LlmModel"] = "gemma4:26b",
        ["llmApiKey"] = "",
        ["Form.LlmRejectAbove"] = "0.9",
        ["Form.TypeOneUrl"] = "http://host.docker.internal:8766",
        ["Form.TranscriptionOn"] = "true",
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

    /// <summary>The mail server as holding both services sealed, mail using <paramref name="mail"/>.</summary>
    private void Holds(MailClassifier mail, MailAiMode mode, bool licensed = false)
    {
        var sealer = _host.Services.GetRequiredService<ISecretSealer>();
        string sealedConfig = new AiServicesConfig(new AiServiceSlot(Gemma, "sk", null), new AiServiceSlot(Laya, null, 0.97), mail).Seal(sealer);
        _host.MailAi.GetAsync(Arg.Any<CancellationToken>()).Returns(new MailAiState(licensed, mode) { SealedHookConfig = sealedConfig });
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
    public async Task The_status_block_shows_mail_recordings_and_summaries_with_both_services_offered_for_mail()
    {
        Holds(MailClassifier.TypeOne, MailAiMode.Hook);
        _host.GroupwareAi.GetAsync(Arg.Any<CancellationToken>()).Returns(new GroupwareAiState(true)
        {
            Transcription = new AiTranscription(new Uri("http://speaches:8000/v1"), "Systran/faster-whisper-small"),
            TranscriptsOn = true,
            ServiceUrl = new Uri("http://host.docker.internal:11434/v1"),
            SummaryModel = "gemma4:26b",
            SummariesOn = true,
        });

        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/ai", Ct);

        html.ShouldContain("<label for=\"mail-uses\">Mail spam detection:</label>");
        html.ShouldContain("<option value=\"type1\" selected=\"selected\">Type 1 model: laya-mlx at http://host.docker.internal:8766</option>");
        html.ShouldContain("<option value=\"llm\">LLM: Ollama gemma4:26b at http://host.docker.internal:11434</option>");
        html.ShouldContain("plus Type 1 model (laya-mlx) at http://host.docker.internal:8766 through Nightware&#x27;s classifier");
        html.ShouldContain("<label for=\"transcription-on\">Call transcription:</label>");
        html.ShouldContain("<option value=\"true\" selected=\"selected\">Transcription server: Systran/faster-whisper-small at http://speaches:8000/v1</option>");
        html.ShouldContain("transcribed by Systran/faster-whisper-small");
        html.ShouldContain("<label for=\"summaries-on\">Call summaries:</label>");
        html.ShouldContain("An API key is stored.");
        html.ShouldContain("value=\"0.97\"");
        html.ShouldNotContain("name=\"llmApiKey\" value");
        html.ShouldNotContain("Nextcloud now summarises with a different service");
    }

    [Fact]
    public async Task Unconfigured_services_are_offered_to_be_set_up_below_and_laya_is_not_an_llm_kind()
    {
        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/ai", Ct);

        html.ShouldContain("LLM (set it up below)");
        html.ShouldContain("Type 1 model (set it up below)");
        html.ShouldContain("<h2>LLM</h2>");
        html.ShouldContain("<h2>Type 1 model</h2>");
        html.ShouldContain("<h2>Transcription server</h2>");
        html.ShouldNotContain("<option value=\"typesafe\"");
    }

    [Fact]
    public async Task Applying_writes_both_backends_and_says_what_each_now_does()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", Fields);

        done.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        done.Headers.Location!.OriginalString.ShouldEndWith("/ai#saved");
        MailAiHook hook = (MailAiHook)_host.MailAi.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).GetArguments()[0]!;
        hook.Enabled.ShouldBeTrue();
        await _host.GroupwareAi.Received(1).ApplyAsync(Arg.Is<GroupwareAiChange>(c => c.SummaryModel == "gemma4:26b"), Arg.Any<CancellationToken>());
        string after = await client.GetStringAsync(done.Headers.Location!.OriginalString, Ct);
        after.ShouldContain("Nightware&#x27;s classifier, using the LLM");
        // The outcome sits right under the Save button, where the page comes back scrolled to.
        int button = after.IndexOf("id=\"save\"", StringComparison.Ordinal);
        int notice = after.IndexOf("<p class=\"notice\" role=\"status\">Saved. ", StringComparison.Ordinal);
        notice.ShouldBeGreaterThan(button);
        notice.ShouldBeLessThan(after.IndexOf("<h2>LLM</h2>", StringComparison.Ordinal));
        after.ShouldContain("0.9 confidence");
    }

    [Fact]
    public async Task Mail_on_the_built_in_filter_keeps_the_services_switched_off()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["Form.Mail"] = "builtin" });

        done.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        MailAiHook hook = (MailAiHook)_host.MailAi.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).GetArguments()[0]!;
        hook.Enabled.ShouldBeFalse();
        string after = await client.GetStringAsync(done.Headers.Location!.OriginalString, Ct);
        after.ShouldContain("built-in spam filter only");
    }

    [Fact]
    public async Task A_failed_backend_is_named_and_the_form_keeps_its_fields_but_not_the_keys()
    {
        Writable();
        _host.GroupwareAi.ApplyAsync(default!, Ct).ReturnsForAnyArgs(Result.Failure(Error.BackendUnavailable("Nextcloud timed out.")));
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["llmApiKey"] = "sk-secret" });

        done.StatusCode.ShouldBe(HttpStatusCode.OK);
        string html = await done.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("Nextcloud: Nextcloud timed out.");
        html.ShouldContain("gemma4:26b");
        html.ShouldNotContain("sk-secret");
    }

    [Fact]
    public async Task A_bad_threshold_kind_or_mail_choice_is_shown_without_writing()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage bad = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["Form.LlmRejectAbove"] = "high" });
        (await bad.Content.ReadAsStringAsync(Ct)).ShouldContain("refusal threshold");

        using HttpResponseMessage kind = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["Form.LlmKind"] = "typesafe" });
        (await kind.Content.ReadAsStringAsync(Ct)).ShouldContain("Choose the kind of LLM");

        using HttpResponseMessage mail = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply", new Dictionary<string, string>(Fields) { ["Form.Mail"] = "type1", ["Form.TypeOneUrl"] = "" });
        (await mail.Content.ReadAsStringAsync(Ct)).ShouldContain("Mail is set to use the Type 1 model");

        await _host.MailAi.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public async Task Forgetting_needs_the_box_ticked()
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
        await _host.MailAi.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public void The_notice_says_when_the_native_stage_did_not_run()
    {
        var input = new AiSettingsInput { Mail = MailClassifier.Llm };
        IndexModel.AppliedNotice(input, new AiApplyOutcome(Result.Success(), Result.Success(), MailAiMode.Native) { Probe = new MailAiProbe(false, null, null) })
            .ShouldContain("did not run on a test message");
        IndexModel.AppliedNotice(input with { Scoring = MailAiScoring.Shadow }, new AiApplyOutcome(Result.Success(), Result.Success(), MailAiMode.Native) { Probe = new MailAiProbe(true, "run", "legitimate") })
            .ShouldContain("without scoring");
        IndexModel.AppliedNotice(input with { Mail = MailClassifier.TypeOne, TypeOneRejectAbove = 0.97 }, new AiApplyOutcome(Result.Success(), Result.Success(), MailAiMode.Hook))
            .ShouldContain("using the Type 1 model; mail it judges junk goes to Junk, and phishing or malware at 0.97");
    }

    [Fact]
    public void The_form_starts_from_what_the_backends_hold()
    {
        var overview = new AiOverview(
            new MailAiView(false, MailAiMode.Hook) { Llm = Gemma, LlmRejectAbove = 0.9, TypeOne = Laya, Mail = MailClassifier.TypeOne },
            new GroupwareAiState(false));

        AiForm form = AiForm.From(overview);

        form.LlmKind.ShouldBe("ollama");
        form.LlmUrl.ShouldBe("http://host.docker.internal:11434");
        form.LlmModel.ShouldBe("gemma4:26b");
        form.LlmRejectAbove.ShouldBe("0.9");
        form.TypeOneUrl.ShouldBe("http://host.docker.internal:8766");
        form.TypeOneRejectAbove.ShouldBeNull();
        form.Mail.ShouldBe("type1");
        form.TranscriptionUrl.ShouldBeNull();
        new AiForm().Mail.ShouldBe("builtin");
        AiForm.ParseMail("nonsense").ShouldBe(MailClassifier.BuiltIn);
    }

    [Fact]
    public async Task The_page_runs_its_own_script_only()
    {
        using HttpResponseMessage page = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetAsync("/ai", Ct);
        string html = await page.Content.ReadAsStringAsync(Ct);

        string policy = page.Headers.GetValues("Content-Security-Policy").Single();
        policy.ShouldContain("script-src 'self'");
        policy.ShouldContain("connect-src 'self'");
        policy.ShouldNotContain("unsafe-inline");
        html.ShouldContain("src=\"/js/ai-settings.js");
    }

    [Fact]
    public async Task Models_are_listed_for_the_script_as_json_and_without_it_as_a_list_on_the_page()
    {
        _host.ModelCatalog.ListAsync(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), null, Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<string>>.Success(["gemma4:26b", "qwen3.8:27b-mlx"]));
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);
        var fields = new Dictionary<string, string> { ["Form.LlmKind"] = "ollama", ["Form.LlmUrl"] = "http://host.docker.internal:11434", ["Form.LlmModel"] = "llama-old" };

        using HttpResponseMessage page = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models", fields);
        string html = await page.Content.ReadAsStringAsync(Ct);
        html.ShouldContain("<select name=\"Form.LlmModel\"");
        html.ShouldContain("<option value=\"qwen3.8:27b-mlx\">");
        html.ShouldContain("<option value=\"llama-old\" selected=\"selected\">");

        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using HttpResponseMessage json = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models",
            new Dictionary<string, string> { ["kind"] = "ollama", ["url"] = "http://host.docker.internal:11434" });
        (await json.Content.ReadAsStringAsync(Ct)).ShouldBe("""{"models":["gemma4:26b","qwen3.8:27b-mlx"]}""");

        _host.ModelCatalog.ListAsync(AiProviderKind.TypeSafe, new Uri("http://host.docker.internal:8766"), null, Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<string>>.Success(["aac6fef/laya-mlx"]));
        using HttpResponseMessage laya = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models",
            new Dictionary<string, string> { ["kind"] = "typesafe", ["url"] = "http://host.docker.internal:8766" });
        (await laya.Content.ReadAsStringAsync(Ct)).ShouldBe("""{"models":["aac6fef/laya-mlx"]}""");

        _host.ModelCatalog.ListAsync(default, default, default, Ct).ReturnsForAnyArgs(Error.Validation("The console cannot reach it.", "url"));
        using HttpResponseMessage failed = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Models", fields);
        (await failed.Content.ReadAsStringAsync(Ct)).ShouldBe("""{"error":"The console cannot reach it."}""");
    }

    [Theory]
    [InlineData(MailAiMode.Off, false, "The mail server's built-in spam filter only")]
    [InlineData(MailAiMode.Hook, false, "The mail server's built-in spam filter, plus Ollama gemma4:26b at http://host.docker.internal:11434 through Nightware's classifier")]
    [InlineData(MailAiMode.Native, false, "The mail server's built-in spam filter, plus Ollama gemma4:26b at http://host.docker.internal:11434 through Stalwart's own AI stage")]
    [InlineData(MailAiMode.Hook, true, "The mail server's built-in spam filter, plus an AI service whose settings this console can no longer read")]
    public void The_mail_line_says_what_reads_inbound_mail(MailAiMode mode, bool unreadable, string expected) =>
        IndexModel.MailStatus(new MailAiView(false, mode) { Llm = Gemma, Mail = MailClassifier.Llm, HookUnreadable = unreadable }).ShouldBe(expected);

    [Fact]
    public void The_type_one_model_is_named_without_a_model()
    {
        IndexModel.ServiceName(Laya with { Url = new Uri("http://host.docker.internal:8766/") }).ShouldBe("Type 1 model (laya-mlx) at http://host.docker.internal:8766");
        IndexModel.AllowOwnScript("default-src 'none'; style-src 'self'").ShouldBe("default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'");
    }

    [Fact]
    public async Task The_page_is_full_width_and_saves_from_the_bottom_of_the_status_block()
    {
        string html = await _host.ClientAs(ConsoleHost.GlobalAdmin).GetStringAsync("/ai", Ct);

        html.ShouldContain("<main id=\"main\" class=\"wide\">");
        int save = html.IndexOf("<button type=\"submit\" id=\"save\">Save</button>", StringComparison.Ordinal);
        save.ShouldBeGreaterThan(html.IndexOf("Call summaries:", StringComparison.Ordinal));
        save.ShouldBeLessThan(html.IndexOf("<h2>LLM</h2>", StringComparison.Ordinal));
        html.ShouldNotContain("Apply to both servers");
        html.ShouldContain("Test the LLM");
        html.ShouldContain("Test the Type 1 model");
    }

    [Fact]
    public async Task Testing_a_service_says_what_it_made_of_the_sample_for_the_script_and_without_it()
    {
        _host.Classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.99));
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage page = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Test", new Dictionary<string, string>(Fields) { ["slot"] = "llm" });
        (await page.Content.ReadAsStringAsync(Ct)).ShouldContain("Working: it called the sample phishing message phishing (0.99)");

        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using HttpResponseMessage json = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Test", new Dictionary<string, string>(Fields) { ["slot"] = "type1" });
        string answer = await json.Content.ReadAsStringAsync(Ct);
        answer.ShouldContain("\"ok\":true");
        await _host.Classifier.Received().ClassifyAsync(Arg.Is<SpamHookConfig>(c => c.Kind == AiProviderKind.TypeSafe && c.Url == new Uri("http://host.docker.internal:8766")), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>());

        _host.Classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("The AI service is unreachable."));
        using HttpResponseMessage down = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Test", new Dictionary<string, string>(Fields) { ["slot"] = "llm" });
        (await down.Content.ReadAsStringAsync(Ct)).ShouldBe("""{"ok":false,"message":"Not working: The AI service is unreachable."}""");
    }

    [Fact]
    public void A_test_that_misses_the_phishing_says_the_service_may_not_suit()
    {
        IndexModel.TestMessage(new AiServiceTest("legitimate", 0.8, TimeSpan.FromSeconds(2.34))).ShouldBe(
            "It answered in 2.3 s, but called the sample phishing message legitimate (0.80): it may not suit spam detection.");
        IndexModel.TestMessage(new AiServiceTest("malware", 0.9, TimeSpan.FromSeconds(12.6))).ShouldBe(
            "Working: it called the sample phishing message malware (0.90) in 13 s.");
    }

    [Fact]
    public async Task Turning_transcription_off_turns_nextcloud_off_but_keeps_the_server()
    {
        Writable();
        HttpClient client = _host.ClientAs(ConsoleHost.GlobalAdmin);

        using HttpResponseMessage done = await ConsoleHost.PostFormAsync(client, "/ai", "/ai?handler=Apply",
            new Dictionary<string, string>(Fields) { ["Form.TranscriptionOn"] = "false", ["Form.SummariesOn"] = "false" });

        done.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        await _host.GroupwareAi.Received(1).TurnOffAsync(Arg.Any<CancellationToken>());
        MailAiHook hook = (MailAiHook)_host.MailAi.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).GetArguments()[0]!;
        AiServicesConfig.Unseal(_host.Services.GetRequiredService<ISecretSealer>(), hook.SealedConfig)!.Transcription!.Server.Model.ShouldBe("Systran/faster-whisper-small");
    }
}
