using Nightware.Domain.Administration;

namespace Nightware.Domain.Tests.Administration;

public sealed class AiServicesTests
{
    [Fact]
    public void Every_kind_round_trips_through_its_key()
    {
        foreach (AiProviderKind kind in AiProviderKinds.All)
        {
            AiProviderKinds.TryParse(kind.Key().ToUpperInvariant(), out AiProviderKind parsed).ShouldBeTrue();
            parsed.ShouldBe(kind);
            kind.Name().ShouldNotBeNullOrWhiteSpace();
        }

        AiProviderKinds.TryParse("skynet", out _).ShouldBeFalse();
        AiProviderKinds.TryParse(null, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(AiProviderKind.Ollama, true, true)]
    [InlineData(AiProviderKind.OpenAiCompatible, true, true)]
    [InlineData(AiProviderKind.Anthropic, false, false)]
    [InlineData(AiProviderKind.Gemini, false, false)]
    [InlineData(AiProviderKind.TypeSafe, false, true)]
    public void Only_openai_compatible_chat_serves_nextcloud_and_cloud_services_have_a_default_url(AiProviderKind kind, bool nextcloud, bool needsUrl)
    {
        kind.ServesNextcloud().ShouldBe(nextcloud);
        kind.NeedsUrl().ShouldBe(needsUrl);
    }

    [Fact]
    public void Nextcloud_reaches_ollama_at_v1_and_other_servers_as_entered()
    {
        AiProviderKind.Ollama.OpenAiBase(new Uri("http://host.docker.internal:11434/")).ShouldBe(new Uri("http://host.docker.internal:11434/v1"));
        AiProviderKind.OpenAiCompatible.OpenAiBase(new Uri("https://api.openai.com/v1")).ShouldBe(new Uri("https://api.openai.com/v1"));
        AiProviderKind.Anthropic.OpenAiBase(null).ShouldBeNull();
    }

    [Fact]
    public void Endpoints_compare_without_trailing_slashes_or_case_in_the_url()
    {
        var a = new AiEndpoint(AiProviderKind.Ollama, new Uri("http://Host:11434/"), "m");
        a.SameAs(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host:11434"), "m")).ShouldBeTrue();
        a.SameAs(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://host:11434"), "other")).ShouldBeFalse();
        a.SameAs(null).ShouldBeFalse();
    }
}
