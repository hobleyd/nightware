using Nightware.Application.Administration;
using Nightware.Application.Administration.Ai;
using Nightware.Domain.Administration;
using Nightware.Domain.Kernel;

namespace Nightware.Application.Tests.Administration;

public sealed class SpamHookTests
{
    private static readonly InboundMessage Message = new("203.0.113.7", "x@paypa1.example", ["alice@acme.example"], [KeyValuePair.Create("Subject", " Hi\r\n")], "body");

    private readonly ISecretSealer _sealer = Substitute.For<ISecretSealer>();
    private readonly IMessageClassifier _classifier = Substitute.For<IMessageClassifier>();
    private readonly ISenderAuthenticator _authenticator = Substitute.For<ISenderAuthenticator>();

    public SpamHookTests() =>
        _authenticator.CheckAsync(default!, default).ReturnsForAnyArgs(Error.BackendUnavailable("not checked"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ClassifyInboundMessage Classify => new(_sealer, _classifier, _authenticator);

    private void Sealed(SpamHookConfig config)
    {
        string json = "";
        _sealer.Seal(SpamHookConfig.SealPurpose, Arg.Do<string>(j => json = j)).Returns("sealed");
        config.Seal(_sealer);
        _sealer.TryUnseal(SpamHookConfig.SealPurpose, "sealed", out Arg.Any<string>()).Returns(c => { c[2] = json; return true; });
    }

    private static readonly SpamHookConfig Config = new(AiProviderKind.Ollama, new Uri("http://ollama:11434"), "gemma", null);

    [Fact]
    public async Task A_config_that_does_not_open_leaves_the_message_alone()
    {
        (SpamHookDecision decision, Error? failure) = await Classify.ExecuteAsync("forged", Message, Ct);

        decision.ShouldBe(SpamHookDecision.Unchanged);
        failure!.Kind.ShouldBe(ErrorKind.Forbidden);
        await _classifier.DidNotReceiveWithAnyArgs().ClassifyAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_failed_or_slow_service_leaves_the_message_alone()
    {
        Sealed(Config);
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(Error.BackendUnavailable("down"));
        (await Classify.ExecuteAsync("sealed", Message, Ct)).Decision.ShouldBe(SpamHookDecision.Unchanged);

        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs<Task<Result<MessageVerdict>>>(_ => throw new OperationCanceledException());
        (SpamHookDecision decision, Error? failure) = await Classify.ExecuteAsync("sealed", Message, Ct);
        decision.ShouldBe(SpamHookDecision.Unchanged);
        failure!.Kind.ShouldBe(ErrorKind.BackendUnavailable);
    }

    [Fact]
    public async Task The_verdict_is_classified_with_the_unsealed_service()
    {
        Sealed(Config with { ApiKey = "k", RejectAbove = 0.95 });
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.99));

        (SpamHookDecision decision, Error? failure) = await Classify.ExecuteAsync("sealed", Message, Ct);

        failure.ShouldBeNull();
        decision.ShouldBe(new SpamHookDecision("phishing; p=0.99; junk=yes", true));
        await _classifier.Received(1).ClassifyAsync(Arg.Is<SpamHookConfig>(c => c.ApiKey == "k" && c.Model == "gemma"), Message, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_senders_authentication_goes_to_the_model_and_a_verified_domain_is_filed_not_refused()
    {
        Sealed(Config with { RejectAbove = 0.95 });
        var verified = new SenderAuthentication("pass", "pass", "pass");
        _authenticator.CheckAsync(Message, Arg.Any<CancellationToken>()).Returns(verified);
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.99));

        (SpamHookDecision decision, _) = await Classify.ExecuteAsync("sealed", Message, Ct);

        decision.ShouldBe(new SpamHookDecision("phishing; p=0.99; junk=yes; dmarc=pass", false));
        await _classifier.Received(1).ClassifyAsync(Arg.Any<SpamHookConfig>(), Arg.Is<InboundMessage>(m => m.Authentication == verified), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_slow_authentication_check_is_given_up_and_the_model_classifies_without_it()
    {
        Sealed(Config with { RejectAbove = 0.95 });
        _authenticator.CheckAsync(default!, Ct).ReturnsForAnyArgs(async c =>
        {
            await Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>());
            return Result<SenderAuthentication>.Success(new SenderAuthentication("pass", "pass", "pass"));
        });
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.99));

        (SpamHookDecision decision, Error? failure) = await Classify.ExecuteAsync("sealed", Message, Ct);

        failure.ShouldBeNull();
        decision.ShouldBe(new SpamHookDecision("phishing; p=0.99; junk=yes", true));
        await _classifier.Received(1).ClassifyAsync(Arg.Any<SpamHookConfig>(), Arg.Is<InboundMessage>(m => m.Authentication == null), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("fail", true)]
    [InlineData("none", true)]
    [InlineData("pass", false)]
    public void Only_mail_whose_from_domain_is_not_verified_is_refused(string dmarc, bool reject) =>
        ClassifyInboundMessage.Decide(Config with { RejectAbove = 0.9 }, new MessageVerdict(SpamCategories.Malware, 0.99), new SenderAuthentication("pass", "none", dmarc))
            .ShouldBe(new SpamHookDecision($"malware; p=0.99; junk=yes; dmarc={dmarc}", reject));

    [Fact]
    public void A_sealed_laya_config_opens_without_a_model_and_others_do_not()
    {
        string json = "";
        _sealer.Seal(SpamHookConfig.SealPurpose, Arg.Do<string>(j => json = j)).Returns("sealed");
        _sealer.TryUnseal(SpamHookConfig.SealPurpose, "sealed", out Arg.Any<string>()).Returns(c => { c[2] = json; return true; });

        new SpamHookConfig(AiProviderKind.TypeSafe, new Uri("http://laya:8766"), "", null).Seal(_sealer);
        SpamHookConfig.Unseal(_sealer, "sealed")!.Kind.ShouldBe(AiProviderKind.TypeSafe);

        new SpamHookConfig(AiProviderKind.Ollama, new Uri("http://ollama:11434"), "", null).Seal(_sealer);
        SpamHookConfig.Unseal(_sealer, "sealed").ShouldBeNull();
    }

    [Fact]
    public async Task The_hook_classifies_with_the_service_mail_uses_and_with_none_on_the_built_in_filter()
    {
        string json = "";
        _sealer.Seal(SpamHookConfig.SealPurpose, Arg.Do<string>(j => json = j)).Returns("sealed");
        _sealer.TryUnseal(SpamHookConfig.SealPurpose, "sealed", out Arg.Any<string>()).Returns(c => { c[2] = json; return true; });
        var llm = new AiServiceSlot(new AiEndpoint(AiProviderKind.Ollama, new Uri("http://ollama:11434"), "gemma"), null, null);
        var typeOne = new AiServiceSlot(new AiEndpoint(AiProviderKind.TypeSafe, new Uri("http://laya:8766"), ""), null, 0.97);
        _classifier.ClassifyAsync(default!, default!, Ct).ReturnsForAnyArgs(new MessageVerdict(SpamCategories.Phishing, 0.99));

        new AiServicesConfig(llm, typeOne, MailClassifier.TypeOne).Seal(_sealer);
        (SpamHookDecision decision, _) = await Classify.ExecuteAsync("sealed", Message, Ct);
        decision.Reject.ShouldBeTrue("the Type 1 model's own threshold applies");
        await _classifier.Received(1).ClassifyAsync(Arg.Is<SpamHookConfig>(c => c.Kind == AiProviderKind.TypeSafe), Arg.Any<InboundMessage>(), Arg.Any<CancellationToken>());

        _classifier.ClearReceivedCalls();
        new AiServicesConfig(llm, typeOne, MailClassifier.BuiltIn).Seal(_sealer);
        (SpamHookDecision unchanged, Error? failure) = await Classify.ExecuteAsync("sealed", Message, Ct);
        unchanged.ShouldBe(SpamHookDecision.Unchanged);
        failure.ShouldBeNull();
        await _classifier.DidNotReceiveWithAnyArgs().ClassifyAsync(default!, default!, Ct);
    }

    [Fact]
    public void Refusing_is_off_until_a_threshold_is_set() =>
        new SpamHookConfig(AiProviderKind.Ollama, null, "m", null).RejectAbove.ShouldBeNull();

    [Theory]
    [InlineData("phishing", 0.97, 0.95, "phishing; p=0.97; junk=yes", true)]
    [InlineData("phishing", 0.90, 0.95, "phishing; p=0.90; junk=yes", false)]
    [InlineData("malware", 0.99, null, "malware; p=0.99; junk=yes", false)]
    [InlineData("bulk_spam", 0.99, 0.5, "bulk_spam; p=0.99; junk=yes", false)]
    [InlineData("bulk_spam", 0.40, 0.95, "bulk_spam; p=0.40; junk=no", false)]
    [InlineData("newsletter", 0.99, 0.95, "newsletter; p=0.99; junk=no", false)]
    [InlineData("legitimate", 1.7, 0.95, "legitimate; p=1.00; junk=no", false)]
    public void Junk_and_refusal_follow_the_category_and_thresholds(string category, double p, double? rejectAbove, string header, bool reject) =>
        ClassifyInboundMessage.Decide(Config with { RejectAbove = rejectAbove }, new MessageVerdict(category, p)).ShouldBe(new SpamHookDecision(header, reject));

    [Fact]
    public void Every_category_has_a_description()
    {
        SpamCategories.All.ShouldAllBe(c => SpamCategories.Descriptions.ContainsKey(c));
        SpamCategories.All.Count(SpamCategories.IsJunk).ShouldBe(3);
    }
}
