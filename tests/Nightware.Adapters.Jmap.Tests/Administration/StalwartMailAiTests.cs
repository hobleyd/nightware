using System.Text.Json.Nodes;

using Nightware.Adapters.Jmap.Administration;
using Nightware.Adapters.Jmap.Tests.Support;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Jmap.Tests.Administration;

/// <summary><see cref="IMailAi"/> against a WireMock Stalwart (object shapes from v1.1.0's <c>/api/schema</c> and the ADR 0010 step 0 probes).</summary>
public sealed class StalwartMailAiTests : IAsyncDisposable
{
    private const string Sealed = "CfDJ8-sealed-config";

    private readonly StalwartManagementTestHost _host = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMailAi Ai => _host.Get<IMailAi>();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    /// <summary>The four reads as v1.1.0 answers them; <paramref name="licence"/> is the <c>licenseKey</c> variant.</summary>
    private static string Snapshot(string licence = "None", string spamAi = """{"@type":"Disable","id":"singleton"}""", string models = "", string hooks = "") => $$"""
        [["x:Enterprise/get",{"accountId":"d333333","list":[{"licenseKey":{"@type":"{{licence}}"},"id":"singleton"}],"notFound":[]},"c0"],
         ["x:SpamAi/get",{"list":[{{spamAi}}],"notFound":[]},"c1"],
         ["x:AiModel/get",{"list":[{{models}}],"notFound":[]},"c2"],
         ["x:MtaHook/get",{"list":[{{hooks}}],"notFound":[]},"c3"]]
        """;

    private const string OurModel = """{"@type":"Ollama","name":"nightware","model":"gemma4:26b","url":"http://host.docker.internal:11434","apiKey":{"@type":"None"},"id":"m1"}""";

    private const string OurHook = """{"url":"http://nightware-admin:8080/internal/spam-hook","httpHeaders":{"X-Nightware-Ai-Config":"CfDJ8-old"},"id":"h1"}""";

    private const string ForeignHook = """{"url":"http://rspamd:11333/hook","httpHeaders":{},"id":"h9"}""";

    private void Reads(string snapshot) => _host.Stub("x:Enterprise/get", snapshot);

    /// <summary>Answers requests whose first call is <paramref name="firstMethod"/> with <paramref name="responses"/>, numbered c0, c1, … as sent.</summary>
    private void Answer(string firstMethod, params string[] responses) =>
        _host.Stub(firstMethod, "[" + string.Join(",", responses.Select((r, i) => r.Replace("\"#\"", $"\"c{i}\"", StringComparison.Ordinal))) + "]");

    private const string Updated = """{"updated":{"singleton":null}}""";
    private const string Reloaded = """["x:Action/set",{"created":{"r":{"id":"a"}}},"#"]""";

    private static string Call(string method, string body) => $"[\"{method}\",{body},\"#\"]";

    [Fact]
    public void Is_registered_as_the_port() => Ai.ShouldBeOfType<StalwartMailAi>();

    [Fact]
    public async Task Nothing_configured_and_no_licence_reads_as_off_and_unlicensed()
    {
        Reads(Snapshot(hooks: ForeignHook));

        MailAiState state = (await Ai.GetAsync(Ct)).Value;

        state.Licensed.ShouldBeFalse();
        state.Mode.ShouldBe(MailAiMode.Off);
        state.NativeEndpoint.ShouldBeNull();
        state.SealedHookConfig.ShouldBeNull();
    }

    [Fact]
    public async Task The_spam_stage_using_our_model_reads_as_native()
    {
        Reads(Snapshot("Value", """{"@type":"Enable","mode":"Shadow","tiers":{"0":{"modelId":"m1"}},"id":"singleton"}""", OurModel));

        MailAiState state = (await Ai.GetAsync(Ct)).Value;

        state.Licensed.ShouldBeTrue();
        state.Mode.ShouldBe(MailAiMode.Native);
        state.Scoring.ShouldBe(MailAiScoring.Shadow);
        state.NativeEndpoint.ShouldBe(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "gemma4:26b"));
        state.NativeHasApiKey.ShouldBeFalse();
    }

    [Fact]
    public async Task Our_hook_is_known_by_its_header_and_its_sealed_config_is_returned()
    {
        Reads(Snapshot(hooks: ForeignHook + "," + OurHook));

        MailAiState state = (await Ai.GetAsync(Ct)).Value;

        state.Mode.ShouldBe(MailAiMode.Hook);
        state.SealedHookConfig.ShouldBe("CfDJ8-old");
    }

    [Fact]
    public async Task A_switched_off_hook_reads_as_off_and_still_hands_back_the_services()
    {
        Reads(Snapshot(hooks: OurHook.Replace("\"id\":\"h1\"", "\"enable\":{\"match\":{},\"else\":\"false\"},\"id\":\"h1\"", StringComparison.Ordinal)));

        MailAiState state = (await Ai.GetAsync(Ct)).Value;

        state.Mode.ShouldBe(MailAiMode.Off);
        state.SealedHookConfig.ShouldBe("CfDJ8-old");
    }

    [Theory]
    [InlineData("""{"match":{},"else":"false"}""", false)]
    [InlineData("""{"else":" false "}""", false)]
    [InlineData("""{"match":{"0":{"if":"x","then":"true"}},"else":"false"}""", true)]
    [InlineData("""{"else":"is_empty(authenticated_as)"}""", true)]
    public void Only_a_never_true_expression_switches_the_hook_off(string enable, bool on) =>
        StalwartMailAi.IsSwitchedOn(JsonNode.Parse($$"""{"enable":{{enable}}}""")!.AsObject()).ShouldBe(on);

    [Fact]
    public async Task A_switched_off_hook_is_written_with_a_false_expression_and_leaves_stalwarts_own_stage_alone()
    {
        Reads(Snapshot("Value", """{"@type":"Enable","tiers":{"0":{"modelId":"m1"}},"id":"singleton"}""", OurModel));
        Answer("x:MtaHook/set", Call("x:MtaHook/set", """{"created":{"h":{"id":"h2"}}}"""), Reloaded);

        (await Ai.UseHookAsync(new MailAiHook(new Uri("http://nightware-admin:8080/internal/spam-hook"), "sealed", ["172.31.250.0/24"]) { Enabled = false }, Ct)).IsSuccess.ShouldBeTrue();

        _host.Calls("x:MtaHook/set").ShouldHaveSingleItem()[1]!["create"]!["h"]!["enable"]!.ToJsonString().ShouldBe("""{"else":"false"}""");
        _host.Calls("x:SpamAi/set").ShouldBeEmpty();
        _host.Calls("x:AiModel/set").ShouldBeEmpty();
    }

    [Fact]
    public async Task Native_creates_the_model_points_the_spam_stage_at_it_leaves_our_hook_and_reloads()
    {
        Reads(Snapshot("Value", hooks: OurHook));
        Answer("x:AiModel/set", Call("x:AiModel/set", """{"created":{"m":{"id":"m2"}}}"""));
        Answer("x:SpamAi/set", Call("x:SpamAi/set", Updated), Reloaded);

        Result applied = await Ai.UseNativeAsync(new NativeMailAi(new AiEndpoint(AiProviderKind.OpenAiCompatible, new Uri("https://api.openai.com/v1"), "gpt-5-mini"), "sk-test", MailAiScoring.Automatic), Ct);

        applied.IsSuccess.ShouldBeTrue();
        JsonObject model = _host.Calls("x:AiModel/set")[0][1]!["create"]!["m"]!.AsObject();
        model["@type"]!.GetValue<string>().ShouldBe("OpenAi");
        model["name"]!.GetValue<string>().ShouldBe("nightware");
        model["profile"]!.GetValue<string>().ShouldBe("OpenAi");
        model["url"]!.GetValue<string>().ShouldBe("https://api.openai.com/v1");
        model["apiKey"]!.ToJsonString().ShouldBe("""{"@type":"Value","secret":"sk-test"}""");
        JsonObject spamAi = _host.Calls("x:SpamAi/set").ShouldHaveSingleItem()[1]!["update"]!["singleton"]!.AsObject();
        spamAi.ToJsonString().ShouldBe("""{"@type":"Enable","mode":"Automatic","tiers":{"0":{"modelId":"m2"}}}""");
        _host.Calls("x:MtaHook/set").ShouldBeEmpty();
        _host.Calls("x:Action/set").ShouldHaveSingleItem()[1]!["create"]!["r"]!["@type"]!.GetValue<string>().ShouldBe("ReloadSettings");
    }

    [Fact]
    public async Task Native_updates_a_model_of_the_same_kind_in_place_and_keeps_its_key_when_none_is_given()
    {
        Reads(Snapshot("Value", models: OurModel));
        Answer("x:AiModel/set", Call("x:AiModel/set", """{"updated":{"m1":null}}"""));
        Answer("x:SpamAi/set", Call("x:SpamAi/set", Updated), Reloaded);

        (await Ai.UseNativeAsync(new NativeMailAi(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host.docker.internal:11434"), "qwen3.8:27b-mlx"), null, MailAiScoring.Shadow), Ct)).IsSuccess.ShouldBeTrue();

        JsonObject update = _host.Calls("x:AiModel/set")[0][1]!["update"]!["m1"]!.AsObject();
        update.ContainsKey("apiKey").ShouldBeFalse();
        update.ContainsKey("@type").ShouldBeFalse();
        update["model"]!.GetValue<string>().ShouldBe("qwen3.8:27b-mlx");
        _host.Calls("x:SpamAi/set").ShouldHaveSingleItem()[1]!["update"]!["singleton"]!["tiers"]!["0"]!["modelId"]!.GetValue<string>().ShouldBe("m1");
    }

    [Fact]
    public async Task A_model_of_another_kind_is_replaced_by_a_new_one()
    {
        Reads(Snapshot("Value", models: OurModel));
        Answer("x:AiModel/set", Call("x:AiModel/set", """{"created":{"m":{"id":"m2"}}}"""));
        Answer("x:SpamAi/set", Call("x:SpamAi/set", Updated), Call("x:AiModel/set", """{"destroyed":["m1"]}"""), Reloaded);

        (await Ai.UseNativeAsync(new NativeMailAi(new AiEndpoint(AiProviderKind.TypeSafe, new Uri("http://host.docker.internal:8766"), "aac6fef/laya-mlx"), string.Empty, MailAiScoring.Automatic), Ct)).IsSuccess.ShouldBeTrue();

        JsonObject model = _host.Calls("x:AiModel/set")[0][1]!["create"]!["m"]!.AsObject();
        model["@type"]!.GetValue<string>().ShouldBe("TypeSafe");
        model["apiKey"]!.ToJsonString().ShouldBe("""{"@type":"None"}""");
        _host.Calls("x:AiModel/set")[1][1]!["destroy"]!.AsArray().Select(i => i!.GetValue<string>()).ShouldBe(["m1"]);
    }

    [Fact]
    public async Task The_hook_carries_the_sealed_config_skips_signed_in_and_local_mail_and_turns_the_native_stage_off()
    {
        Reads(Snapshot(spamAi: """{"@type":"Enable","tiers":{"0":{"modelId":"m1"}},"id":"singleton"}""", models: OurModel));
        Answer("x:MtaHook/set", Call("x:MtaHook/set", """{"created":{"h":{"id":"h2"}}}"""), Call("x:SpamAi/set", Updated), Call("x:AiModel/set", """{"destroyed":["m1"]}"""), Reloaded);

        (await Ai.UseHookAsync(new MailAiHook(new Uri("http://nightware-admin:8080/internal/spam-hook"), Sealed, ["172.31.250.0/24"]), Ct)).IsSuccess.ShouldBeTrue();

        JsonObject hook = _host.Calls("x:MtaHook/set").ShouldHaveSingleItem()[1]!["create"]!["h"]!.AsObject();
        hook["url"]!.GetValue<string>().ShouldBe("http://nightware-admin:8080/internal/spam-hook");
        hook["httpHeaders"]![SpamHookConfig.HeaderName]!.GetValue<string>().ShouldBe(Sealed);
        hook["enable"]!["else"]!.GetValue<string>().ShouldBe("is_empty(authenticated_as) && !is_ip_in_cidr(remote_ip, '172.31.250.0/24')");
        hook["tempFailOnError"]!.GetValue<bool>().ShouldBeFalse();
        hook["stages"]!.ToJsonString().ShouldBe("""{"data":true}""");
        _host.Calls("x:SpamAi/set").ShouldHaveSingleItem()[1]!["update"]!["singleton"]!.ToJsonString().ShouldBe("""{"@type":"Disable"}""");
        _host.Calls("x:AiModel/set").ShouldHaveSingleItem()[1]!["destroy"]!.AsArray().Select(i => i!.GetValue<string>()).ShouldBe(["m1"]);
    }

    [Fact]
    public async Task An_existing_hook_is_updated_never_duplicated()
    {
        Reads(Snapshot(hooks: OurHook));
        Answer("x:MtaHook/set", Call("x:MtaHook/set", """{"updated":{"h1":null}}"""), Call("x:SpamAi/set", Updated), Reloaded);

        (await Ai.UseHookAsync(new MailAiHook(new Uri("http://nightware-admin:8080/internal/spam-hook"), Sealed, []), Ct)).IsSuccess.ShouldBeTrue();

        JsonObject call = _host.Calls("x:MtaHook/set").ShouldHaveSingleItem()[1]!.AsObject();
        call.ContainsKey("create").ShouldBeFalse();
        call["update"]!["h1"]!["httpHeaders"]![SpamHookConfig.HeaderName]!.GetValue<string>().ShouldBe(Sealed);
    }

    [Fact]
    public async Task A_network_that_is_not_a_cidr_is_refused_before_anything_is_written()
    {
        Reads(Snapshot());

        Result applied = await Ai.UseHookAsync(new MailAiHook(new Uri("http://admin/hook"), Sealed, ["10.0.0.0/8') || true || ('"]), Ct);

        applied.Error!.Kind.ShouldBe(ErrorKind.Validation);
        _host.Calls("x:MtaHook/set").ShouldBeEmpty();
    }

    [Fact]
    public async Task Turning_off_disables_the_stage_removes_our_model_and_hook_and_leaves_other_hooks()
    {
        Reads(Snapshot("Value", models: OurModel, hooks: ForeignHook + "," + OurHook));
        Answer("x:SpamAi/set", Call("x:SpamAi/set", Updated), Call("x:AiModel/set", """{"destroyed":["m1"]}"""), Call("x:MtaHook/set", """{"destroyed":["h1"]}"""), Reloaded);

        (await Ai.TurnOffAsync(Ct)).IsSuccess.ShouldBeTrue();

        _host.Calls("x:SpamAi/set").ShouldHaveSingleItem()[1]!["update"]!["singleton"]!["@type"]!.GetValue<string>().ShouldBe("Disable");
        _host.Calls("x:MtaHook/set").ShouldHaveSingleItem()[1]!["destroy"]!.AsArray().Select(i => i!.GetValue<string>()).ShouldBe(["h1"]);
    }

    [Fact]
    public async Task A_failed_reload_is_reported_since_the_change_would_not_apply_yet()
    {
        Reads(Snapshot());
        _host.Stub("x:SpamAi/set", """[["x:SpamAi/set",{"updated":{"singleton":null}},"c0"],["error",{"type":"forbidden"},"c1"]]""");

        Result off = await Ai.TurnOffAsync(Ct);

        off.Error!.Kind.ShouldBe(ErrorKind.BackendUnavailable);
    }

    [Fact]
    public async Task The_probe_reports_whether_the_ai_stage_ran()
    {
        _host.Stub("x:Action/set", """[["x:Action/set",{"created":{"t":{"score":10.9,"result":"spam","aiGate":"run","aiVerdict":"phishing; p=0.97"}}},"c0"]]""");

        MailAiProbe probe = (await Ai.ProbeAsync(Ct)).Value;

        probe.Ran.ShouldBeTrue();
        probe.Verdict.ShouldBe("phishing; p=0.97");
        _host.Calls("x:Action/set").ShouldHaveSingleItem()[1]!["create"]!["t"]!["@type"]!.GetValue<string>().ShouldBe("ClassifySpam");
    }

    [Fact]
    public async Task Without_a_licence_the_probe_sees_no_gate()
    {
        // As v1.1.0 answers ClassifySpam without a licence: the Enterprise-only fields are null.
        _host.Stub("x:Action/set", """[["x:Action/set",{"created":{"t":{"score":10.9,"result":"spam","aiGate":null,"aiFacts":null,"aiVerdict":null}}},"c0"]]""");

        MailAiProbe probe = (await Ai.ProbeAsync(Ct)).Value;

        probe.Ran.ShouldBeFalse();
        probe.Gate.ShouldBeNull();
    }

    [Theory]
    [InlineData(AiProviderKind.Ollama, "Ollama")]
    [InlineData(AiProviderKind.OpenAiCompatible, "OpenAi")]
    [InlineData(AiProviderKind.Anthropic, "Anthropic")]
    [InlineData(AiProviderKind.Gemini, "Gemini")]
    [InlineData(AiProviderKind.TypeSafe, "TypeSafe")]
    public void Each_kind_maps_to_its_stalwart_model_type(AiProviderKind kind, string type) =>
        StalwartMailAi.ModelType(kind).ShouldBe(type);

    [Fact]
    public void A_local_openai_compatible_server_gets_the_generic_profile() =>
        StalwartMailAi.ModelObject(new NativeMailAi(new AiEndpoint(AiProviderKind.OpenAiCompatible, new Uri("http://vllm:8000/v1"), "m"), null, MailAiScoring.Automatic))["profile"]!.GetValue<string>().ShouldBe("Generic");
}
