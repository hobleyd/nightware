using Nightware.Application.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class AiSettingsTests
{
    private static readonly AiEndpoint Ollama = new(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "gemma4:26b");
    private static readonly AiTranscription Speaches = new(new Uri("http://speaches:8000/v1"), "Systran/faster-whisper-small");

    private readonly AdminTestBed _bed = new();
    private readonly IMailAi _mail = Substitute.For<IMailAi>();
    private readonly IGroupwareAi _groupware = Substitute.For<IGroupwareAi>();
    private readonly FakeSealer _sealer = new();
    private readonly AiOptions _options = new() { SpamHookUrl = new Uri("http://nightware-admin:8080/internal/spam-hook") };

    private static CancellationToken Ct => AdminTestBed.Ct;

    public AiSettingsTests()
    {
        _bed.ActAsGlobal();
        _options.SkipNetworks.Add("172.31.250.0/24");
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Off));
        _mail.UseNativeAsync(default!, Ct).ReturnsForAnyArgs(Result.Success());
        _mail.UseHookAsync(default!, Ct).ReturnsForAnyArgs(Result.Success());
        _mail.TurnOffAsync(Ct).Returns(Result.Success());
        _mail.ProbeAsync(Ct).Returns(new MailAiProbe(true, "run", "phishing"));
        _groupware.GetAsync(Ct).Returns(new GroupwareAiState(false));
        _groupware.ApplyAsync(default!, Ct).ReturnsForAnyArgs(Result.Success());
        _groupware.TurnOffAsync(Ct).Returns(Result.Success());
        _filing.EnsureAllAsync(Ct).Returns(new JunkFilingReport(3, ["own@acme.example"], []));
    }

    private GetAiSettings Get => new(_bed.Actor, _mail, _groupware, _sealer);

    private readonly IMailboxJunkFiling _filing = Substitute.For<IMailboxJunkFiling>();

    private readonly IAiModelCatalog _catalog = Substitute.For<IAiModelCatalog>();

    private ApplyAiSettings Apply => new(_bed.Actor, _mail, _groupware, _sealer, _options, _filing, _bed.Audit, _catalog);

    private static AiSettingsInput Input(AiProviderKind kind = AiProviderKind.Ollama, string? url = "http://host.docker.internal:11434", string? key = null) => new()
    {
        Kind = kind,
        Url = url,
        Model = "gemma4:26b",
        ApiKey = key,
        SpamOn = true,
        SummariesOn = kind.ServesNextcloud(),
        TranscriptionUrl = "http://speaches:8000/v1",
        TranscriptionModel = "Systran/faster-whisper-small",
    };

    [Fact]
    public async Task Only_global_admins_read_or_apply()
    {
        _bed.ActAsEntityAdmin();

        (await Get.ExecuteAsync(Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
        (await Apply.ExecuteAsync(Input(), Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
        await _mail.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public async Task Without_a_licence_the_hook_gets_the_service_sealed_and_nextcloud_gets_its_v1()
    {
        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(key: "k1"), Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Hook);
        MailAiHook hook = (MailAiHook)_mail.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).GetArguments()[0]!;
        hook.Url.ShouldBe(_options.SpamHookUrl);
        hook.SkipNetworks.ShouldBe(["172.31.250.0/24"]);
        SpamHookConfig config = SpamHookConfig.Unseal(_sealer, hook.SealedConfig)!;
        config.Endpoint.ShouldBe(Ollama);
        config.ApiKey.ShouldBe("k1");
        config.RejectAbove.ShouldBeNull("refusing is off until an admin sets a threshold");
        await _groupware.Received(1).ApplyAsync(
            Arg.Is<GroupwareAiChange>(c => c.ServiceUrl == new Uri("http://host.docker.internal:11434/v1") && c.SummaryModel == "gemma4:26b" && c.ApiKey == "k1" && c.Transcription == Speaches && c.TranscriptionApiKey == string.Empty),
            Ct);
        _bed.Audit.Single("ai.settings").Details["mail"].ShouldBe("Hook");
    }

    [Fact]
    public async Task The_hook_sets_every_mailbox_to_file_junk_and_the_native_stage_does_not()
    {
        AiApplyOutcome hook = (await Apply.ExecuteAsync(Input(), Ct)).Value;
        hook.JunkFiling!.Value.Value.OwnFilter.ShouldBe(["own@acme.example"]);
        await _filing.Received(1).EnsureAllAsync(Ct);

        _filing.ClearReceivedCalls();
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Off));
        (await Apply.ExecuteAsync(Input(), Ct)).Value.JunkFiling.ShouldBeNull();
        await _filing.DidNotReceive().EnsureAllAsync(Ct);
    }

    [Fact]
    public async Task With_a_licence_stalwart_runs_its_own_stage_and_is_probed()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Off));

        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(AiProviderKind.Anthropic, url: null, key: "ant") with { SummariesOn = false }, Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Native);
        outcome.Probe!.Ran.ShouldBeTrue();
        await _mail.Received(1).UseNativeAsync(Arg.Is<NativeMailAi>(n => n.Endpoint.Kind == AiProviderKind.Anthropic && n.Endpoint.Url == null && n.ApiKey == "ant"), Ct);
        await _mail.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public async Task A_blank_key_keeps_the_hooks_key_for_the_same_service_and_drops_it_for_another()
    {
        string old = new SpamHookConfig(AiProviderKind.OpenAiCompatible, new Uri("https://api.openai.com/v1"), "gpt", "sk-old").Seal(_sealer);
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook) { SealedHookConfig = old });

        await Apply.ExecuteAsync(Input(AiProviderKind.OpenAiCompatible, "https://api.openai.com/v1") with { SummariesOn = false }, Ct);
        await Apply.ExecuteAsync(Input(AiProviderKind.OpenAiCompatible, "http://vllm:8000/v1") with { SummariesOn = false }, Ct);

        MailAiHook[] hooks = [.. _mail.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).Select(c => (MailAiHook)c.GetArguments()[0]!)];
        SpamHookConfig.Unseal(_sealer, hooks[0].SealedConfig)!.ApiKey.ShouldBe("sk-old");
        SpamHookConfig.Unseal(_sealer, hooks[1].SealedConfig)!.ApiKey.ShouldBeNull();
    }

    [Fact]
    public async Task A_blank_key_keeps_stalwarts_native_key_only_for_the_same_kind_and_url()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Native) { NativeEndpoint = Ollama, NativeHasApiKey = true });

        await Apply.ExecuteAsync(Input(), Ct);
        await Apply.ExecuteAsync(Input(url: "http://ollama.lan:11434"), Ct);

        NativeMailAi[] calls = [.. _mail.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IMailAi.UseNativeAsync)).Select(c => (NativeMailAi)c.GetArguments()[0]!)];
        calls[0].ApiKey.ShouldBeNull();
        calls[1].ApiKey.ShouldBe(string.Empty);
    }

    [Fact]
    public async Task Losing_the_licence_asks_for_the_key_again_since_stalwart_never_returns_it()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Native) { NativeEndpoint = Ollama, NativeHasApiKey = true });

        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(), Ct)).Value;

        outcome.Mail.Error!.Target.ShouldBe("apiKey");
        await _mail.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
        outcome.Groupware.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_service_nextcloud_cannot_use_still_gives_it_transcripts_against_the_transcription_server()
    {
        await Apply.ExecuteAsync(Input(AiProviderKind.TypeSafe, "http://host.docker.internal:8766") with { SummariesOn = false, TranscriptionApiKey = "stt" }, Ct);

        await _groupware.Received(1).ApplyAsync(
            Arg.Is<GroupwareAiChange>(c => c.ServiceUrl == Speaches.Url && c.SummaryModel == null && c.ApiKey == "stt" && c.TranscriptionApiKey == "stt"),
            Ct);
    }

    [Fact]
    public async Task No_transcription_turns_nextcloud_off_and_no_spam_turns_the_mail_server_off()
    {
        AiApplyOutcome outcome = (await Apply.ExecuteAsync(new AiSettingsInput(), Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Off);
        await _mail.Received(1).TurnOffAsync(Ct);
        await _groupware.Received(1).TurnOffAsync(Ct);
    }

    [Fact]
    public async Task One_backend_failing_leaves_the_other_applied()
    {
        _groupware.GetAsync(Ct).Returns(Error.BackendUnavailable("Nextcloud is unreachable."));

        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(), Ct)).Value;

        outcome.Mail.IsSuccess.ShouldBeTrue();
        outcome.Groupware.Error!.Kind.ShouldBe(ErrorKind.BackendUnavailable);
        _bed.Audit.Single("ai.settings").Succeeded.ShouldBeFalse();
    }

    [Theory]
    [InlineData(AiProviderKind.Ollama, null, "gemma", "url")]
    [InlineData(AiProviderKind.Ollama, "ftp://x", "gemma", "url")]
    [InlineData(AiProviderKind.Ollama, "http://x:11434", "", "model")]
    public void The_service_is_validated(AiProviderKind kind, string? url, string model, string target) =>
        ApplyAiSettings.Validate(new AiSettingsInput { Kind = kind, Url = url, Model = model, SpamOn = true }).Error!.Target.ShouldBe(target);

    [Fact]
    public async Task Laya_mlx_needs_no_model_and_a_posted_one_is_ignored()
    {
        var laya = new AiSettingsInput { Kind = AiProviderKind.TypeSafe, Url = "http://host.docker.internal:8766", Model = "anything", SpamOn = true };

        ApplyAiSettings.Validate(laya with { Model = null }).IsSuccess.ShouldBeTrue();
        await Apply.ExecuteAsync(laya, Ct);

        MailAiHook hook = (MailAiHook)_mail.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).GetArguments()[0]!;
        SpamHookConfig config = SpamHookConfig.Unseal(_sealer, hook.SealedConfig)!;
        config.Kind.ShouldBe(AiProviderKind.TypeSafe);
        config.Model.ShouldBeEmpty();
    }

    [Fact]
    public async Task Stalwarts_own_stage_is_told_the_model_the_laya_bridge_serves()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Off));
        _catalog.ListAsync(AiProviderKind.TypeSafe, new Uri("http://host.docker.internal:8766"), null, Ct)
            .Returns(Result<IReadOnlyList<string>>.Success(["aac6fef/laya-mlx"]));

        await Apply.ExecuteAsync(new AiSettingsInput { Kind = AiProviderKind.TypeSafe, Url = "http://host.docker.internal:8766", SpamOn = true }, Ct);

        await _mail.Received(1).UseNativeAsync(Arg.Is<NativeMailAi>(n => n.Endpoint.Model == "aac6fef/laya-mlx"), Arg.Any<CancellationToken>());

        _catalog.ListAsync(default, default, default, Ct).ReturnsForAnyArgs(Error.Validation("unreachable", "url"));
        AiApplyOutcome failed = (await Apply.ExecuteAsync(new AiSettingsInput { Kind = AiProviderKind.TypeSafe, Url = "http://host.docker.internal:8766", SpamOn = true }, Ct)).Value;
        failed.Mail.Error!.Target.ShouldBe("url");
    }

    [Fact]
    public void Cloud_services_need_no_url() =>
        ApplyAiSettings.Validate(new AiSettingsInput { Kind = AiProviderKind.Gemini, Model = "gemini-3-flash", SpamOn = true }).IsSuccess.ShouldBeTrue();

    [Fact]
    public void Summaries_need_an_openai_compatible_service_and_transcripts()
    {
        ApplyAiSettings.Validate(Input(AiProviderKind.Anthropic, null) with { SummariesOn = true }).Error!.Target.ShouldBe("summariesOn");
        ApplyAiSettings.Validate(Input() with { TranscriptionUrl = null, TranscriptionModel = null }).Error!.Target.ShouldBe("summariesOn");
    }

    [Fact]
    public void A_transcription_server_needs_its_model_and_thresholds_stay_in_range()
    {
        ApplyAiSettings.Validate(Input() with { TranscriptionModel = "" }).Error!.Target.ShouldBe("transcriptionModel");
        ApplyAiSettings.Validate(Input() with { RejectAbove = 0.2 }).Error!.Target.ShouldBe("rejectAbove");
        ApplyAiSettings.Validate(Input() with { RejectAbove = null }).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Reading_unseals_the_hook_without_its_key_and_flags_one_that_no_longer_opens()
    {
        string sealedConfig = new SpamHookConfig(AiProviderKind.Ollama, Ollama.Url, Ollama.Model, "secret") { RejectAbove = null }.Seal(_sealer);
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook) { SealedHookConfig = sealedConfig });

        AiOverview overview = (await Get.ExecuteAsync(Ct)).Value;

        overview.Mail.Value.Endpoint.ShouldBe(Ollama);
        overview.Mail.Value.HasApiKey.ShouldBeTrue();
        overview.Mail.Value.RejectAbove.ShouldBeNull();
        overview.Service.ShouldBe(Ollama);

        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook) { SealedHookConfig = "garbage" });
        (await Get.ExecuteAsync(Ct)).Value.Mail.Value.HookUnreadable.ShouldBeTrue();
    }

    [Fact]
    public async Task The_form_starts_from_nextclouds_service_when_the_mail_server_has_none_and_drift_is_shown()
    {
        _groupware.GetAsync(Ct).Returns(new GroupwareAiState(true) { ServiceUrl = new Uri("http://host.docker.internal:11434/v1"), SummaryModel = "qwen", SummariesOn = true });

        AiOverview overview = (await Get.ExecuteAsync(Ct)).Value;
        overview.Service.ShouldBe(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "qwen"));
        overview.GroupwareDiffers.ShouldBeFalse();

        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Native) { NativeEndpoint = Ollama });
        (await Get.ExecuteAsync(Ct)).Value.GroupwareDiffers.ShouldBeTrue();
    }

    [Fact]
    public void A_sealed_config_opens_only_under_its_purpose()
    {
        string sealedConfig = new SpamHookConfig(AiProviderKind.TypeSafe, new Uri("http://laya:8766"), "aac6fef/laya-mlx", null) { JunkAbove = 0.7 }.Seal(_sealer);

        SpamHookConfig config = SpamHookConfig.Unseal(_sealer, sealedConfig)!;
        config.Kind.ShouldBe(AiProviderKind.TypeSafe);
        config.JunkAbove.ShouldBe(0.7);
        _sealer.TryUnseal("dns-token:cloudflare:x", sealedConfig, out _).ShouldBeFalse();
        SpamHookConfig.Unseal(_sealer, null).ShouldBeNull();
    }

    /// <summary>Purpose-bound and reversible, like Data Protection, without a key ring.</summary>
    private sealed class FakeSealer : ISecretSealer
    {
        public string Seal(string purpose, string secret) => purpose + "|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret));

        public bool TryUnseal(string purpose, string sealedSecret, out string secret)
        {
            secret = string.Empty;
            if (!sealedSecret.StartsWith(purpose + "|", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                secret = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(sealedSecret[(purpose.Length + 1)..]));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }
}
