namespace EnCn.LiveTranslator.App.Tests;

public sealed class ProviderHealthPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

    private static TranslationProviderHealthSnapshot Health(string provider = "Microsoft Translator",
        TranslationProviderAvailability state = TranslationProviderAvailability.CoolingDown,
        TranslationProviderFailureKind failure = TranslationProviderFailureKind.RateLimited,
        DateTimeOffset? retryAt = null) => new(provider, state, failure, "HTTP 429", null, 429,
            "Raw diagnostic text must not enter the status UI: credential-like-value", retryAt, 1, Now);

    [Fact]
    public void CooldownRemainsVisibleBeyondTwoObservationWindowsAndDoesNotClaimRecoveryAtExpiry()
    {
        var health = Health(retryAt: Now.AddSeconds(67));
        var work = new TranslationWorkActivitySnapshot(4, 0, 0, 0, false, []) { ProviderHealth = [health] };
        var runtime = new TranslationRuntimeActivitySnapshot(work, new(), true, false, false);
        Assert.Contains("67 s", ProviderHealthPresentation.Summary(runtime.ProviderHealth, Now, "en"));
        Assert.Contains("36 s", ProviderHealthPresentation.Summary(runtime.ProviderHealth, Now.AddSeconds(31), "en"));
        Assert.Contains("6 s", ProviderHealthPresentation.Summary(runtime.ProviderHealth, Now.AddSeconds(61), "en"));
        var due = ProviderHealthPresentation.Summary(runtime.ProviderHealth, Now.AddSeconds(67), "en");
        Assert.Contains("Waiting for automatic retry", due);
        Assert.DoesNotContain("quota", due, StringComparison.OrdinalIgnoreCase);
        Assert.Single(runtime.ProviderHealth);
        Assert.Equal(4, runtime.PendingRequests);
    }

    [Fact]
    public void AccountActionDoesNotBecomeAutomaticRetryEvenWithAnOldDeadline()
    {
        var health = Health(state: TranslationProviderAvailability.RequiresAction,
            failure: TranslationProviderFailureKind.QuotaExhausted, retryAt: Now.AddMinutes(1));
        var text = ProviderHealthPresentation.Format(health, Now, "en");
        Assert.Contains("quota exhausted", text);
        Assert.Contains("Action required", text);
        Assert.DoesNotContain("automatically", text);
        Assert.DoesNotContain("%", text);
        Assert.DoesNotContain("credential-like-value", text);
    }

    [Fact]
    public void HealthyBranchRemainsIndependentAndConfirmedSuccessRemovesWarning()
    {
        var microsoft = Health();
        var codex = Health("Codex CLI", TranslationProviderAvailability.Ready);
        Assert.Same(microsoft, ProviderHealthPresentation.ForLane([microsoft, codex], machine: true, refinement: false));
        Assert.Null(ProviderHealthPresentation.ForLane([microsoft, codex], machine: true, refinement: true));
        var probing = microsoft with { State = TranslationProviderAvailability.Probing };
        Assert.Contains("Checking service recovery", ProviderHealthPresentation.Format(probing, Now, "en"));
        Assert.Single(ProviderHealthPresentation.Visible([probing, codex]));
        Assert.Empty(ProviderHealthPresentation.Summary([microsoft with { State = TranslationProviderAvailability.Ready }, codex], Now, "en"));
        var disabledCodex = codex with { State = TranslationProviderAvailability.RequiresAction };
        Assert.Same(disabledCodex, ProviderHealthPresentation.ForLane([disabledCodex], machine: false, refinement: false));
        Assert.Same(disabledCodex, ProviderHealthPresentation.ForLane([microsoft, disabledCodex], machine: true, refinement: true));
    }

    [Theory]
    [InlineData("focus_anchor", "Capture", true)]
    [InlineData("focus_anchor", "Failure", false)]
    [InlineData("progress_observed", "Capture", true)]
    [InlineData("provider_progress", "Request", true)]
    [InlineData("provider_progress", "Failure", false)]
    [InlineData("provider_error", "Failure", false)]
    [InlineData("provider_request_complete", "FastTranslation", false)]
    [InlineData("translation_published", "Delivery", false)]
    public void HideHeartbeatNoiseButPreserveActualErrorsAndResults(string eventName, string category, bool hidden) =>
        Assert.Equal(hidden, ProviderHealthPresentation.IsObservationNoise(eventName, category));

    [Fact]
    public void ProviderStatusChromeIsLocalizedWithoutUsingRawProviderMessages()
    {
        foreach (var kind in Enum.GetValues<TranslationProviderFailureKind>())
        foreach (var state in Enum.GetValues<TranslationProviderAvailability>().Where(value => value != TranslationProviderAvailability.Ready))
        {
            var health = Health(state: state, failure: kind, retryAt: Now.AddSeconds(1));
            var english = ProviderHealthPresentation.Format(health, Now, "en");
            Assert.DoesNotContain(english, character => character is >= '\u2e80' and <= '\u9fff');
            Assert.DoesNotContain("Raw diagnostic", english);
            Assert.NotEqual(english, ProviderHealthPresentation.Format(health, Now, "zh-Hant"));
        }
    }
}
