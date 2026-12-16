using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ResilientTranslationProviderTests
{
    private static readonly TranslationRequestItem[] Items = [new("one", "dialogue", "Hello")];
    private static readonly IReadOnlyDictionary<string, string> Result = new Dictionary<string, string> { ["one"] = "你好" };
    private static Task<IReadOnlyDictionary<string, string>> Call(ResilientTranslationProvider provider, CancellationToken token = default) =>
        provider.TranslateAsync(Items, new AppSettings { PrimaryTranslationEngine = "test" }, null, token);
    private static TranslationProviderException Rate(TimeSpan? delay = null) => new("rate", true, "HTTP 429", delay,
        failureKind: TranslationProviderFailureKind.RateLimited, serviceErrorCode: "429001", httpStatusCode: 429);
    private static TaskCompletionSource<IReadOnlyDictionary<string, string>> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Fake(Func<int, CancellationToken, Task<IReadOnlyDictionary<string, string>>> action) :
        ITranslationProvider, ITranslationProviderCapacity, ITranslationProviderResultQuality
    {
        public int Calls;
        public string DisplayName => "Microsoft Translator";
        public int MaximumBatchItems => 10;
        public long MaximumBatchUtf8Bytes => 1234;
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.FromMilliseconds(7);
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            action(Interlocked.Increment(ref Calls), cancellationToken);
    }

    [Fact]
    public async Task RateLimitBlocksNewBatchesUntilRetryAndWaitingCanBeCancelled()
    {
        var clock = new Clock();
        var inner = new Fake((_, _) => Task.FromException<IReadOnlyDictionary<string, string>>(Rate(TimeSpan.FromMinutes(8))));
        await using var provider = new ResilientTranslationProvider(inner, clock);
        var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        Assert.Equal(TimeSpan.FromMinutes(8), failure.RetryAfter);
        var health = Assert.Single(provider.ProviderHealth);
        Assert.Equal(TranslationProviderAvailability.CoolingDown, health.State);
        Assert.Equal(clock.Now.AddMinutes(8), health.RetryAtUtc);
        Assert.Equal("429001", health.ServiceErrorCode);
        using var cancellation = new CancellationTokenSource();
        var waiting = Call(provider, cancellation.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, inner.Calls);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(health, Assert.Single(provider.ProviderHealth));
    }

    [Fact]
    public async Task RecoveryAdmitsOneProbeBeforeReleasingOtherCallers()
    {
        var clock = new Clock();
        var probe = Signal();
        var inner = new Fake((call, _) => call switch
        {
            1 => Task.FromException<IReadOnlyDictionary<string, string>>(Rate()),
            2 => probe.Task,
            _ => Task.FromResult(Result),
        });
        await using var provider = new ResilientTranslationProvider(inner, clock);
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        clock.Now = provider.ProviderHealth[0].RetryAtUtc!.Value;
        var first = Call(provider);
        var second = Call(provider);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(TranslationProviderAvailability.Probing, provider.ProviderHealth[0].State);
        Assert.False(second.IsCompleted);
        probe.SetResult(Result);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, inner.Calls);
        Assert.Equal(TranslationProviderAvailability.Ready, provider.ProviderHealth[0].State);
        Assert.Equal(0, provider.ProviderHealth[0].ConsecutiveFailures);
    }

    [Fact]
    public async Task ExcessiveServerDelayKeepsLimitAndWaitRemainsCancellable()
    {
        var inner = new Fake((_, _) => Task.FromException<IReadOnlyDictionary<string, string>>(Rate(TimeSpan.MaxValue)));
        await using var provider = new ResilientTranslationProvider(inner, new Clock());
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        Assert.Equal(DateTimeOffset.MaxValue, provider.ProviderHealth[0].RetryAtUtc);
        using var cancellation = new CancellationTokenSource();
        var waiting = Call(provider, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task RepeatedRecoveryFailureBackoffSurvivesNewBatches()
    {
        var clock = new Clock();
        var inner = new Fake((_, _) => Task.FromException<IReadOnlyDictionary<string, string>>(Rate()));
        await using var provider = new ResilientTranslationProvider(inner, clock);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
            Assert.Equal(TimeSpan.FromSeconds(Math.Min(600, 65 * Math.Pow(2, attempt - 1))), failure.RetryAfter);
            Assert.Equal(attempt, provider.ProviderHealth[0].ConsecutiveFailures);
            clock.Now = provider.ProviderHealth[0].RetryAtUtc!.Value;
        }
        Assert.Equal(5, inner.Calls);
    }

    [Theory]
    [InlineData((int)TranslationProviderFailureKind.QuotaExhausted)]
    [InlineData((int)TranslationProviderFailureKind.Authentication)]
    [InlineData((int)TranslationProviderFailureKind.AccessDenied)]
    public async Task AccountFailuresDisableAutomaticSubmissions(int failureKind)
    {
        var kind = (TranslationProviderFailureKind)failureKind;
        var inner = new Fake((_, _) => Task.FromException<IReadOnlyDictionary<string, string>>(new TranslationProviderException(
            "account", false, "HTTP 403", failureKind: kind, serviceErrorCode: "403001", httpStatusCode: 403)));
        await using var provider = new ResilientTranslationProvider(inner);
        for (var i = 0; i < 4; i++)
        {
            var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
            Assert.True(failure.IsConfigurationError);
        }
        Assert.Equal(1, inner.Calls);
        Assert.Equal(TranslationProviderAvailability.RequiresAction, provider.ProviderHealth[0].State);
        Assert.Null(provider.ProviderHealth[0].RetryAtUtc);
    }

    [Fact]
    public async Task LateSuccessAndLateFailureCannotClearOrDowngradeNewLimit()
    {
        var clock = new Clock();
        var lateSuccess = Signal();
        var lateFailure = Signal();
        var inner = new Fake((call, _) => call switch
        {
            1 => lateSuccess.Task,
            2 => lateFailure.Task,
            _ => Task.FromException<IReadOnlyDictionary<string, string>>(Rate()),
        });
        await using var provider = new ResilientTranslationProvider(inner, clock);
        var first = Call(provider);
        var second = Call(provider);
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        var health = provider.ProviderHealth[0];
        lateSuccess.SetResult(Result);
        await first;
        lateFailure.SetException(new HttpRequestException("network"));
        await Assert.ThrowsAsync<TranslationProviderException>(() => second);
        Assert.Equal(health, provider.ProviderHealth[0]);
        Assert.Equal(1, health.ConsecutiveFailures);
    }

    [Fact]
    public async Task CancelledProbeAllowsNextCallerToProbe()
    {
        var clock = new Clock();
        var inner = new Fake(async (call, token) =>
        {
            if (call == 1) throw Rate();
            if (call == 2) await Task.Delay(Timeout.Infinite, token);
            return Result;
        });
        await using var provider = new ResilientTranslationProvider(inner, clock);
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        clock.Now = provider.ProviderHealth[0].RetryAtUtc!.Value;
        using var cancellation = new CancellationTokenSource();
        var first = Call(provider, cancellation.Token);
        var second = Call(provider);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(Result, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, inner.Calls);
        Assert.Equal(TranslationProviderAvailability.Ready, provider.ProviderHealth[0].State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentLateRateLimitPreservesLongerServerDeadline(bool firstIsRate)
    {
        var clock = new Clock();
        var late = Signal();
        var inner = new Fake((call, _) => call == 1 ? late.Task :
            Task.FromException<IReadOnlyDictionary<string, string>>(firstIsRate ? Rate() : new HttpRequestException("network")));
        await using var provider = new ResilientTranslationProvider(inner, clock);
        var old = Call(provider);
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        late.SetException(Rate(TimeSpan.FromMinutes(8)));
        await Assert.ThrowsAsync<TranslationProviderException>(() => old);
        var health = provider.ProviderHealth[0];
        Assert.Equal(TranslationProviderFailureKind.RateLimited, health.FailureKind);
        Assert.Equal(clock.Now.AddMinutes(8), health.RetryAtUtc);
        Assert.Equal(1, health.ConsecutiveFailures);
        Assert.Equal(2, inner.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItemRejectionAndCapacityDoNotDisableTheService(bool capacity)
    {
        var inner = new Fake((call, _) => call == 1
            ? Task.FromException<IReadOnlyDictionary<string, string>>(new TranslationProviderException("item", false, "HTTP 400", isCapacityError: capacity))
            : Task.FromResult(Result));
        await using var provider = new ResilientTranslationProvider(inner);
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        Assert.Equal(TranslationProviderAvailability.Ready, provider.ProviderHealth[0].State);
        await Call(provider);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task WrappedDictionaryPreservesDraftQualityCapacityAndIdentity()
    {
        var inner = new Fake((_, _) => Task.FromResult(Result));
        await using var provider = new ResilientTranslationProvider(inner);
        var observed = new List<TranslationProviderItem>();
        await provider.TranslateStreamingAsync(Items, new AppSettings { PrimaryTranslationEngine = "test" }, null, observed.Add, CancellationToken.None);
        Assert.Equal(TranslationResultQuality.MachineDraft, Assert.Single(observed).Quality);
        Assert.Equal(10, provider.MaximumBatchItems);
        Assert.Equal(1234, provider.MaximumBatchUtf8Bytes);
        Assert.Equal(TimeSpan.FromMilliseconds(7), provider.MinimumRequestInterval(new AppSettings { PrimaryTranslationEngine = "test" }));
        Assert.Equal(TranslationProviderIdentity.For(inner), TranslationProviderIdentity.For(provider));
    }

    [Fact]
    public async Task NetworkFailureGetsCooldownAndSanitizedHealthMessage()
    {
        var inner = new Fake((_, _) => Task.FromException<IReadOnlyDictionary<string, string>>(new HttpRequestException("secret-response-url")));
        await using var provider = new ResilientTranslationProvider(inner);
        await Assert.ThrowsAsync<TranslationProviderException>(() => Call(provider));
        Assert.Equal(TranslationProviderFailureKind.Network, provider.ProviderHealth[0].FailureKind);
        Assert.DoesNotContain("secret", provider.ProviderHealth[0].Message);
    }

    
}
