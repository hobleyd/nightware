using System.Text.Json.Nodes;

using Nightware.Adapters.Dav.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Adapters.Dav.Tests.Administration;

/// <summary><see cref="IGroupwareAi"/> against a WireMock Nextcloud (shapes from the ADR 0010 step 0 probe on Nextcloud 35, integration_openai 5.0.0).</summary>
public sealed class NextcloudGroupwareAiTests : IDisposable
{
    private const string Apps = "/ocs/v1.php/cloud/apps";
    private const string App = "/ocs/v1.php/cloud/apps/integration_openai";
    private const string Config = "/ocs/v2.php/apps/provisioning_api/api/v1/config/apps/";
    private const string AdminConfig = "/index.php/apps/integration_openai/admin-config";

    private readonly NextcloudAdminServer _nextcloud = new();

    public void Dispose() => _nextcloud.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IGroupwareAi Ai => _nextcloud.Get<IGroupwareAi>();

    private IReadOnlyList<WireMock.RequestMessage> Sent(string method, string path) =>
        [.. _nextcloud.Requests.Select(static e => (WireMock.RequestMessage)e.RequestMessage!).Where(r => r.Method == method && r.AbsolutePath == path)];

    private void Enabled(bool on) =>
        _nextcloud.Answer("GET", Apps, 200, 100, on ? """{"apps":["calendar","integration_openai","spreed"]}""" : """{"apps":["calendar","spreed"]}""");

    private void Value(string app, string key, string value) =>
        _nextcloud.AnswerRaw("GET", Config + app + "/" + key, 200, "{\"ocs\":{\"meta\":{\"status\":\"ok\",\"statuscode\":200,\"message\":\"OK\"},\"data\":{\"data\":" + System.Text.Json.JsonSerializer.Serialize(value) + "}}}");

    private void Configured(bool on = true)
    {
        Enabled(on);
        Value("integration_openai", "url", "http://host.docker.internal:11434/v1");
        Value("integration_openai", "default_completion_model_id", "gemma4:26b");
        Value("integration_openai", "llm_provider_enabled", "1");
        Value("integration_openai", "api_key", "");
        Value("integration_openai", "stt_url", "http://speaches:8000/v1");
        Value("integration_openai", "default_stt_model_id", "Systran/faster-whisper-small");
        Value("integration_openai", "stt_api_key", "stt-secret");
        Value("spreed", "call_recording_transcription", "yes");
        Value("spreed", "call_recording_summary", "yes");
    }

    private void Writable()
    {
        _nextcloud.Answer("POST", App, 200, 100);
        _nextcloud.Answer("DELETE", App, 200, 100);
        _nextcloud.AnswerRaw("PUT", AdminConfig, 200, "\"\"");
        _nextcloud.AnswerRaw("PUT", AdminConfig + "/sensitive", 200, "\"\"");
        _nextcloud.AnswerRaw("POST", Config + "spreed/call_recording_transcription", 200, NextcloudAdminServer.Envelope(200));
        _nextcloud.AnswerRaw("POST", Config + "spreed/call_recording_summary", 200, NextcloudAdminServer.Envelope(200));
    }

    private static JsonObject Values(WireMock.RequestMessage request) => JsonNode.Parse(request.Body!)!["values"]!.AsObject();

    private static GroupwareAiChange Change(string? key = null, string? summary = "gemma4:26b") =>
        new(new Uri("http://host.docker.internal:11434/v1"), summary, key, new AiTranscription(new Uri("http://speaches:8000/v1"), "Systran/faster-whisper-small"), null);

    [Fact]
    public void Is_registered_as_the_port() => Ai.ShouldBeOfType<NextcloudGroupwareAi>();

    [Fact]
    public async Task Reads_the_services_models_and_whether_keys_are_set_never_the_keys()
    {
        Configured();

        GroupwareAiState state = (await Ai.GetAsync(Ct)).Value;

        state.Enabled.ShouldBeTrue();
        state.ServiceUrl.ShouldBe(new Uri("http://host.docker.internal:11434/v1"));
        state.SummaryModel.ShouldBe("gemma4:26b");
        state.HasApiKey.ShouldBeFalse();
        state.Transcription.ShouldBe(new AiTranscription(new Uri("http://speaches:8000/v1"), "Systran/faster-whisper-small"));
        state.HasTranscriptionApiKey.ShouldBeTrue();
        state.TranscriptsOn.ShouldBeTrue();
        state.SummariesOn.ShouldBeTrue();
        state.ToString().ShouldNotContain("stt-secret");
    }

    [Fact]
    public async Task A_disabled_app_is_off_whatever_its_leftover_settings_say()
    {
        Configured(on: false);

        GroupwareAiState state = (await Ai.GetAsync(Ct)).Value;

        state.TranscriptsOn.ShouldBeFalse();
        state.SummariesOn.ShouldBeFalse();
    }

    [Fact]
    public async Task Without_a_transcription_url_transcripts_use_the_main_one()
    {
        Configured();
        Value("integration_openai", "stt_url", "");

        GroupwareAiState state = (await Ai.GetAsync(Ct)).Value;

        state.Transcription!.Url.ShouldBe(new Uri("http://host.docker.internal:11434/v1"));
    }

    [Fact]
    public async Task Applying_enables_the_app_writes_keys_through_the_sensitive_route_and_turns_on_talk()
    {
        Writable();

        (await Ai.ApplyAsync(Change(key: "sk-1"), Ct)).IsSuccess.ShouldBeTrue();

        Sent("POST", App).ShouldHaveSingleItem();
        JsonObject sensitive = Values(Sent("PUT", AdminConfig + "/sensitive").ShouldHaveSingleItem());
        sensitive["url"]!.GetValue<string>().ShouldBe("http://host.docker.internal:11434/v1");
        sensitive["api_key"]!.GetValue<string>().ShouldBe("sk-1");
        sensitive.ContainsKey("stt_api_key").ShouldBeFalse();
        WireMock.RequestMessage plain = Sent("PUT", AdminConfig).ShouldHaveSingleItem();
        plain.Headers!["OCS-APIRequest"].ShouldBe(["true"]);
        JsonObject settings = Values(plain);
        settings["default_completion_model_id"]!.GetValue<string>().ShouldBe("gemma4:26b");
        settings["llm_provider_enabled"]!.GetValue<bool>().ShouldBeTrue();
        settings["tts_provider_enabled"]!.GetValue<bool>().ShouldBeFalse();
        settings.ContainsKey("api_key").ShouldBeFalse();
        JsonNode.Parse(Sent("POST", Config + "spreed/call_recording_summary").ShouldHaveSingleItem().Body!)!["value"]!.GetValue<string>().ShouldBe("yes");
    }

    [Fact]
    public async Task Without_a_summary_model_summaries_are_off()
    {
        Writable();

        (await Ai.ApplyAsync(Change(summary: null), Ct)).IsSuccess.ShouldBeTrue();

        Values(Sent("PUT", AdminConfig).ShouldHaveSingleItem())["llm_provider_enabled"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(Sent("POST", Config + "spreed/call_recording_summary").ShouldHaveSingleItem().Body!)!["value"]!.GetValue<string>().ShouldBe("no");
    }

    [Fact]
    public async Task An_app_that_cannot_be_enabled_says_configure_sh_installs_it()
    {
        _nextcloud.Answer("POST", App, 200, 998, message: "app not found");

        Result applied = await Ai.ApplyAsync(Change(), Ct);

        applied.Error!.Message.ShouldContain("configure.sh");
        Sent("PUT", AdminConfig).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_setting_is_an_error()
    {
        Writable();
        _nextcloud.AnswerRaw("PUT", AdminConfig + "/sensitive", 403, """{"message":"Password confirmation is required"}""");

        Result applied = await Ai.ApplyAsync(Change(), Ct);

        applied.Error!.Message.ShouldContain("403");
    }

    [Fact]
    public async Task Turning_off_stops_talk_and_disables_the_app()
    {
        Writable();
        Enabled(true);

        (await Ai.TurnOffAsync(Ct)).IsSuccess.ShouldBeTrue();

        JsonNode.Parse(Sent("POST", Config + "spreed/call_recording_transcription").ShouldHaveSingleItem().Body!)!["value"]!.GetValue<string>().ShouldBe("no");
        Sent("DELETE", App).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Turning_off_a_disabled_app_only_stops_talk()
    {
        Writable();
        Enabled(false);

        (await Ai.TurnOffAsync(Ct)).IsSuccess.ShouldBeTrue();

        Sent("DELETE", App).ShouldBeEmpty();
    }
}
