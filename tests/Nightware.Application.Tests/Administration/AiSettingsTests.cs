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

    private static readonly Uri Laya = new("http://host.docker.internal:8766");

    private static AiSettingsInput Input(AiProviderKind kind = AiProviderKind.Ollama, string? url = "http://host.docker.internal:11434", string? key = null) => new()
    {
        LlmKind = kind,
        LlmUrl = url,
        LlmModel = "gemma4:26b",
        LlmApiKey = key,
        Mail = MailClassifier.Llm,
        SummariesOn = kind.ServesNextcloud(),
        TranscriptionUrl = "http://speaches:8000/v1",
        TranscriptionModel = "Systran/faster-whisper-small",
    };

    private MailAiHook Hook(int index = 0) =>
        (MailAiHook)_mail.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IMailAi.UseHookAsync)).ElementAt(index).GetArguments()[0]!;

    private AiServicesConfig Stored(MailAiHook hook) => AiServicesConfig.Unseal(_sealer, hook.SealedConfig)!;

    private void Keeps(AiServicesConfig services, MailAiMode mode = MailAiMode.Off, bool licensed = false) =>
        _mail.GetAsync(Ct).Returns(new MailAiState(licensed, mode) { SealedHookConfig = services.Seal(_sealer) });

    [Fact]
    public async Task Only_global_admins_read_or_apply()
    {
        _bed.ActAsEntityAdmin();

        (await Get.ExecuteAsync(Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
        (await Apply.ExecuteAsync(Input(), Ct)).Error!.Kind.ShouldBe(ErrorKind.Forbidden);
        await _mail.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public async Task Without_a_licence_mail_on_the_llm_switches_the_hook_on_with_both_services_and_nextcloud_gets_its_v1()
    {
        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(key: "k1") with { TypeOneUrl = Laya.AbsoluteUri, TypeOneRejectAbove = 0.9 }, Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Hook);
        MailAiHook hook = Hook();
        hook.Enabled.ShouldBeTrue();
        hook.Url.ShouldBe(_options.SpamHookUrl);
        hook.SkipNetworks.ShouldBe(["172.31.250.0/24"]);
        AiServicesConfig services = Stored(hook);
        services.Mail.ShouldBe(MailClassifier.Llm);
        services.Llm!.Endpoint.ShouldBe(Ollama);
        services.Llm.ApiKey.ShouldBe("k1");
        services.Llm.RejectAbove.ShouldBeNull("refusing is off until an admin sets a threshold");
        services.TypeOne!.Endpoint.ShouldBe(new AiEndpoint(AiProviderKind.TypeSafe, Laya, string.Empty));
        services.TypeOne.RejectAbove.ShouldBe(0.9);
        services.ForHook()!.Model.ShouldBe("gemma4:26b");
        await _groupware.Received(1).ApplyAsync(
            Arg.Is<GroupwareAiChange>(c => c.ServiceUrl == new Uri("http://host.docker.internal:11434/v1") && c.SummaryModel == "gemma4:26b" && c.ApiKey == "k1" && c.Transcription == Speaches && c.TranscriptionApiKey == string.Empty),
            Ct);
        _bed.Audit.Single("ai.settings").Details["mail"].ShouldBe("Hook");
        _bed.Audit.Single("ai.settings").Details["mailUses"].ShouldBe("Llm");
    }

    [Fact]
    public async Task Mail_on_the_type_one_model_classifies_with_it_and_keeps_the_llm_for_summaries()
    {
        await Apply.ExecuteAsync(Input() with { TypeOneUrl = Laya.AbsoluteUri, Mail = MailClassifier.TypeOne }, Ct);

        AiServicesConfig services = Stored(Hook());
        services.Mail.ShouldBe(MailClassifier.TypeOne);
        services.ForHook()!.Kind.ShouldBe(AiProviderKind.TypeSafe);
        await _groupware.Received(1).ApplyAsync(Arg.Is<GroupwareAiChange>(c => c.SummaryModel == "gemma4:26b"), Ct);
    }

    [Fact]
    public async Task The_built_in_filter_turns_the_classifier_off_but_keeps_both_services_in_a_switched_off_hook()
    {
        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input() with { TypeOneUrl = Laya.AbsoluteUri, Mail = MailClassifier.BuiltIn }, Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Off);
        await _mail.Received(1).TurnOffAsync(Ct);
        MailAiHook hook = Hook();
        hook.Enabled.ShouldBeFalse();
        Stored(hook).Llm.ShouldNotBeNull();
        Stored(hook).TypeOne.ShouldNotBeNull();
        Stored(hook).ForHook().ShouldBeNull();
        await _filing.DidNotReceiveWithAnyArgs().EnsureAllAsync(Ct);
    }

    [Fact]
    public async Task No_service_at_all_forgets_them_and_no_transcription_turns_nextcloud_off()
    {
        AiApplyOutcome outcome = (await Apply.ExecuteAsync(new AiSettingsInput(), Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Off);
        await _mail.Received(1).TurnOffAsync(Ct);
        await _mail.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
        await _groupware.Received(1).TurnOffAsync(Ct);
    }

    [Fact]
    public async Task The_hook_sets_every_mailbox_to_file_junk_and_the_native_stage_does_not()
    {
        AiApplyOutcome hook = (await Apply.ExecuteAsync(Input(), Ct)).Value;
        hook.JunkFiling!.Value.Value.Ensured.ShouldBe(3);

        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Off));
        AiApplyOutcome native = (await Apply.ExecuteAsync(Input(), Ct)).Value;
        native.JunkFiling.ShouldBeNull();
        await _filing.Received(1).EnsureAllAsync(Ct);
    }

    [Fact]
    public async Task With_a_licence_stalwart_runs_its_own_stage_keeps_the_services_beside_it_and_is_probed()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Off));

        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(AiProviderKind.Anthropic, null, "sk-ant") with { Scoring = MailAiScoring.Shadow }, Ct)).Value;

        outcome.MailMode.ShouldBe(MailAiMode.Native);
        outcome.Probe!.Ran.ShouldBeTrue();
        await _mail.Received(1).UseNativeAsync(Arg.Is<NativeMailAi>(n => n.Endpoint.Kind == AiProviderKind.Anthropic && n.ApiKey == "sk-ant" && n.Scoring == MailAiScoring.Shadow), Ct);
        Hook().Enabled.ShouldBeFalse();
        Stored(Hook()).Llm!.ApiKey.ShouldBe("sk-ant");
    }

    [Fact]
    public async Task A_blank_key_keeps_each_services_stored_key_for_the_same_service_and_drops_it_for_another()
    {
        Keeps(new AiServicesConfig(new AiServiceSlot(Ollama, "kept", 0.95), new AiServiceSlot(new AiEndpoint(AiProviderKind.TypeSafe, Laya, ""), "laya-key", null), MailClassifier.Llm), MailAiMode.Hook);

        await Apply.ExecuteAsync(Input() with { TypeOneUrl = Laya.AbsoluteUri, LlmRejectAbove = 0.95 }, Ct);
        await Apply.ExecuteAsync(Input("http://other:11434") with { TypeOneUrl = "http://other:8766" }, Ct);

        Stored(Hook(0)).Llm!.ApiKey.ShouldBe("kept");
        Stored(Hook(0)).TypeOne!.ApiKey.ShouldBe("laya-key");
        Stored(Hook(1)).Llm!.ApiKey.ShouldBeNull();
        Stored(Hook(1)).TypeOne!.ApiKey.ShouldBeNull();
    }

    private static AiSettingsInput Input(string url) => Input() with { LlmUrl = url };

    [Fact]
    public async Task A_blank_key_keeps_stalwarts_native_key_only_for_the_same_kind_and_url()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Native) { NativeEndpoint = Ollama, NativeHasApiKey = true });

        await Apply.ExecuteAsync(Input(), Ct);
        await Apply.ExecuteAsync(Input(AiProviderKind.OpenAiCompatible, "https://api.openai.com/v1"), Ct);

        await _mail.Received(1).UseNativeAsync(Arg.Is<NativeMailAi>(n => n.ApiKey == null), Ct);
        await _mail.Received(1).UseNativeAsync(Arg.Is<NativeMailAi>(n => n.ApiKey == string.Empty), Ct);
    }

    [Fact]
    public async Task Losing_the_licence_asks_for_the_key_again_since_stalwart_never_returns_it()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Native) { NativeEndpoint = Ollama, NativeHasApiKey = true });

        AiApplyOutcome outcome = (await Apply.ExecuteAsync(Input(), Ct)).Value;

        outcome.Mail.Error!.Target.ShouldBe("llmApiKey");
        await _mail.DidNotReceiveWithAnyArgs().UseHookAsync(default!, Ct);
    }

    [Fact]
    public async Task An_llm_nextcloud_cannot_use_still_gives_it_transcripts_against_the_transcription_server()
    {
        await Apply.ExecuteAsync(Input(AiProviderKind.Gemini, null, "g") with { SummariesOn = false, TranscriptionApiKey = "stt" }, Ct);

        await _groupware.Received(1).ApplyAsync(
            Arg.Is<GroupwareAiChange>(c => c.ServiceUrl == Speaches.Url && c.SummaryModel == null && c.ApiKey == "stt" && c.TranscriptionApiKey == "stt"), Ct);
    }

    [Fact]
    public async Task Transcription_off_keeps_the_server_and_its_key_for_turning_it_on_again()
    {
        await Apply.ExecuteAsync(Input() with { SummariesOn = false, TranscriptionOn = false, TranscriptionApiKey = "stt" }, Ct);
        await _groupware.Received(1).TurnOffAsync(Ct);
        AiServicesConfig kept = Stored(Hook());
        kept.Transcription!.Server.ShouldBe(Speaches);
        kept.Transcription.ApiKey.ShouldBe("stt");

        Keeps(kept, MailAiMode.Hook);
        await Apply.ExecuteAsync(Input() with { SummariesOn = false, TranscriptionOn = true }, Ct);
        await _groupware.Received(1).ApplyAsync(Arg.Is<GroupwareAiChange>(c => c.TranscriptionApiKey == "stt" && c.ApiKey == "stt"), Ct);
    }

    [Fact]
    public void Transcription_on_needs_a_server_and_summaries_need_transcription_on()
    {
        ApplyAiSettings.Validate(new AiSettingsInput { TranscriptionOn = true }).Error!.Target.ShouldBe("transcriptionOn");
        ApplyAiSettings.Validate(Input() with { TranscriptionOn = false }).Error!.Target.ShouldBe("summariesOn");
        ApplyAiSettings.Validate(Input() with { TranscriptionOn = false, SummariesOn = false }).IsSuccess.ShouldBeTrue();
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
    [InlineData(AiProviderKind.Ollama, null, "gemma", "llmUrl")]
    [InlineData(AiProviderKind.Ollama, "ftp://x", "gemma", "llmUrl")]
    [InlineData(AiProviderKind.Ollama, "http://x:11434", "", "llmModel")]
    [InlineData(AiProviderKind.TypeSafe, "http://x:8766", "m", "llmKind")]
    public void The_llm_is_validated(AiProviderKind kind, string? url, string model, string target) =>
        ApplyAiSettings.Validate(new AiSettingsInput { LlmKind = kind, LlmUrl = url, LlmModel = model, Mail = MailClassifier.Llm }).Error!.Target.ShouldBe(target);

    [Fact]
    public void Mail_and_summaries_must_name_a_service_that_was_set_up()
    {
        ApplyAiSettings.Validate(new AiSettingsInput { Mail = MailClassifier.Llm }).Error!.Target.ShouldBe("mail");
        ApplyAiSettings.Validate(new AiSettingsInput { Mail = MailClassifier.TypeOne }).Error!.Target.ShouldBe("mail");
        ApplyAiSettings.Validate(new AiSettingsInput { TypeOneUrl = "ftp://x", Mail = MailClassifier.TypeOne }).Error!.Target.ShouldBe("typeOneUrl");
        ApplyAiSettings.Validate(new AiSettingsInput { TypeOneUrl = Laya.AbsoluteUri, Mail = MailClassifier.TypeOne }).IsSuccess.ShouldBeTrue();
        ApplyAiSettings.Validate(new AiSettingsInput { SummariesOn = true, TranscriptionUrl = "http://s/v1", TranscriptionModel = "w" }).Error!.Target.ShouldBe("summariesOn");
    }

    [Fact]
    public async Task Stalwarts_own_stage_is_told_the_model_the_laya_bridge_serves()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Off));
        _catalog.ListAsync(AiProviderKind.TypeSafe, Laya, null, Ct).Returns(Result<IReadOnlyList<string>>.Success(["aac6fef/laya-mlx"]));
        var input = new AiSettingsInput { TypeOneUrl = Laya.AbsoluteUri, Mail = MailClassifier.TypeOne };

        await Apply.ExecuteAsync(input, Ct);

        await _mail.Received(1).UseNativeAsync(Arg.Is<NativeMailAi>(n => n.Endpoint.Model == "aac6fef/laya-mlx"), Arg.Any<CancellationToken>());

        _catalog.ListAsync(default, default, default, Ct).ReturnsForAnyArgs(Error.Validation("unreachable", "url"));
        (await Apply.ExecuteAsync(input, Ct)).Value.Mail.Error!.Target.ShouldBe("url");
    }

    [Fact]
    public void Cloud_llms_need_no_url() =>
        ApplyAiSettings.Validate(new AiSettingsInput { LlmKind = AiProviderKind.Gemini, LlmModel = "gemini-3-flash", Mail = MailClassifier.Llm }).IsSuccess.ShouldBeTrue();

    [Fact]
    public void Summaries_need_an_openai_compatible_llm_and_transcripts()
    {
        ApplyAiSettings.Validate(Input(AiProviderKind.Anthropic, null) with { SummariesOn = true }).Error!.Target.ShouldBe("summariesOn");
        ApplyAiSettings.Validate(Input() with { TranscriptionUrl = null, TranscriptionModel = null }).Error!.Target.ShouldBe("summariesOn");
    }

    [Fact]
    public void A_transcription_server_needs_its_model_and_thresholds_stay_in_range()
    {
        ApplyAiSettings.Validate(Input() with { TranscriptionModel = "" }).Error!.Target.ShouldBe("transcriptionModel");
        ApplyAiSettings.Validate(Input() with { LlmRejectAbove = 0.2 }).Error!.Target.ShouldBe("llmRejectAbove");
        ApplyAiSettings.Validate(Input() with { TypeOneUrl = Laya.AbsoluteUri, TypeOneRejectAbove = 1.5 }).Error!.Target.ShouldBe("typeOneRejectAbove");
        ApplyAiSettings.Validate(Input() with { LlmRejectAbove = null }).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Reading_opens_both_services_without_their_keys_and_flags_settings_that_no_longer_open()
    {
        Keeps(new AiServicesConfig(new AiServiceSlot(Ollama, "secret", 0.9), new AiServiceSlot(new AiEndpoint(AiProviderKind.TypeSafe, Laya, ""), null, null), MailClassifier.TypeOne), MailAiMode.Hook);

        MailAiView mail = (await Get.ExecuteAsync(Ct)).Value.Mail.Value;

        mail.Llm.ShouldBe(Ollama);
        mail.LlmHasKey.ShouldBeTrue();
        mail.LlmRejectAbove.ShouldBe(0.9);
        mail.TypeOne!.Url.ShouldBe(Laya);
        mail.TypeOneHasKey.ShouldBeFalse();
        mail.Mail.ShouldBe(MailClassifier.TypeOne);
        mail.Endpoint!.Kind.ShouldBe(AiProviderKind.TypeSafe);

        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook) { SealedHookConfig = "garbage" });
        (await Get.ExecuteAsync(Ct)).Value.Mail.Value.HookUnreadable.ShouldBeTrue();
    }

    [Fact]
    public async Task A_classifier_set_up_before_there_were_two_services_reads_into_its_slot()
    {
        string single = new SpamHookConfig(AiProviderKind.TypeSafe, Laya, "", "k") { RejectAbove = 0.97 }.Seal(_sealer);
        _mail.GetAsync(Ct).Returns(new MailAiState(false, MailAiMode.Hook) { SealedHookConfig = single });

        MailAiView mail = (await Get.ExecuteAsync(Ct)).Value.Mail.Value;

        mail.TypeOne!.Url.ShouldBe(Laya);
        mail.TypeOneRejectAbove.ShouldBe(0.97);
        mail.Mail.ShouldBe(MailClassifier.TypeOne);
        mail.Llm.ShouldBeNull();
    }

    [Fact]
    public async Task Stalwarts_own_stage_without_kept_services_reads_as_the_service_mail_uses()
    {
        _mail.GetAsync(Ct).Returns(new MailAiState(true, MailAiMode.Native) { NativeEndpoint = Ollama, NativeHasApiKey = true });

        MailAiView mail = (await Get.ExecuteAsync(Ct)).Value.Mail.Value;

        mail.Llm.ShouldBe(Ollama);
        mail.Mail.ShouldBe(MailClassifier.Llm);
        mail.Endpoint.ShouldBe(Ollama);
    }

    [Fact]
    public async Task The_form_starts_from_nextclouds_llm_when_the_mail_server_has_none_and_drift_is_shown()
    {
        _groupware.GetAsync(Ct).Returns(new GroupwareAiState(true) { ServiceUrl = new Uri("http://host.docker.internal:11434/v1"), SummaryModel = "qwen", SummariesOn = true });

        AiOverview overview = (await Get.ExecuteAsync(Ct)).Value;
        overview.Llm.ShouldBe(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "qwen"));
        overview.GroupwareDiffers.ShouldBeFalse();

        Keeps(new AiServicesConfig(new AiServiceSlot(Ollama, null, null), null, MailClassifier.BuiltIn));
        (await Get.ExecuteAsync(Ct)).Value.GroupwareDiffers.ShouldBeTrue();
    }

    [Fact]
    public void Services_seal_under_the_hooks_purpose_only()
    {
        string sealedConfig = new AiServicesConfig(null, new AiServiceSlot(new AiEndpoint(AiProviderKind.TypeSafe, Laya, ""), null, null), MailClassifier.TypeOne).Seal(_sealer);

        AiServicesConfig.Unseal(_sealer, sealedConfig)!.Mail.ShouldBe(MailClassifier.TypeOne);
        _sealer.TryUnseal("dns-token:cloudflare:x", sealedConfig, out _).ShouldBeFalse();
        AiServicesConfig.Unseal(_sealer, null).ShouldBeNull();
        AiServicesConfig.Empty.IsEmpty.ShouldBeTrue();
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
