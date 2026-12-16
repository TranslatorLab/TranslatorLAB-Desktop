using System.Collections.Concurrent;
using System.Text.Json;
using EnCn.LiveTranslator.App;
using Xunit;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RpgMakerScreenCancellationRaceTests
{
    [Fact]
    public async Task AllObsoleteAttemptsAreMarkedBeforeTheFirstCancellationCallbackCanBlock()
    {
        var result = await RunProbeAsync();
        Assert.False(result.SecondOldResultPublishedWhileFirstCancellationBlocked);
        Assert.False(result.SecondOldResultPublishedAfterCancellation);
        Assert.True(result.AdvanceCompleted);
        Assert.Equal(2, result.ProviderStarts.Length);
    }

    internal sealed record ProbeResult(bool SecondOldResultPublishedWhileFirstCancellationBlocked,
        bool SecondOldResultPublishedAfterCancellation, bool AdvanceCompleted,
        string FirstCancelled, string SecondCallback, string[] ProviderStarts, object[] Trace);

    internal static async Task<ProbeResult> RunProbeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rpgm-cancel-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var provider = new BarrierProvider();
        TranslationCoordinator? coordinator = null;
        try
        {
            var cache = new TranslationCache(Path.Combine(directory, "translations.json"));
            // A controlled provider uses two normal scheduler lanes. No real
            // backend, model, socket or game is constructed by this fixture.
            var settings = new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN",
                PrimaryTranslationEngine = "controlled-memory-provider", WorkerParallelism = 3 };
            // Lane one is reserved for foreground. Lanes two and three each
            // carry one of the blocked background attempts.
            coordinator = new TranslationCoordinator(cache, provider, settings,
                minimumRequestInterval: TimeSpan.Zero);
            const string first = "Old cancelled row A", second = "Old cancelled row B";
            var firstWaiter = coordinator.RequestAsync("dialogue", first, priority: TranslationCoordinator.RequestPriority.Background);
            var secondWaiter = coordinator.RequestAsync("dialogue", second, priority: TranslationCoordinator.RequestPriority.Background);
            await provider.WaitBothStarted();
            // This is a real shared-owner promotion: SuspendColdBackground
            // preserves the two active background batches carrying Live interest.
            coordinator.AdvanceFocusGeneration(1, [coordinator.TextId("dialogue", first, ""), coordinator.TextId("dialogue", second, "")]);
            coordinator.SuspendColdBackground();
            Assert.False(provider.FirstCancellation.Task.IsCompleted);
            provider.ArmCancellationBarrier();
            var advance = Task.Run(() => coordinator.AdvanceFocusGeneration(2, discardObsoleteResults: true));
            string firstCancelled = "", other = "";
            bool during;
            try
            {
                firstCancelled = await provider.FirstCancellation.Task.WaitAsync(TimeSpan.FromSeconds(8));
                other = firstCancelled == first ? second : first;
                // The first synchronous cancellation callback remains blocked.
                // The other batch has not received cancellation yet, so this
                // exercises the mark-all-before-cancel publication boundary.
                provider.EmitLate(other);
                during = cache.TryGet("en", "zh-CN", "dialogue", "", other, out _);
                provider.Trace.Enqueue(new { phase = "second_callback_observed", published = during, source = other });
            }
            finally { provider.ReleaseFirstCancellation.Set(); }
            await advance.WaitAsync(TimeSpan.FromSeconds(8));
            await Task.WhenAll(firstWaiter, secondWaiter).WaitAsync(TimeSpan.FromSeconds(8));
            var after = cache.TryGet("en", "zh-CN", "dialogue", "", other, out _);
            var result = new ProbeResult(during, after, advance.IsCompletedSuccessfully,
                firstCancelled, other, provider.Starts.ToArray(), provider.Trace.ToArray());
            var traceDirectory = Environment.GetEnvironmentVariable("EN_CN_LT_TEST_TRACE_DIRECTORY");
            if (!string.IsNullOrEmpty(traceDirectory))
            {
                Directory.CreateDirectory(traceDirectory);
                var label = Environment.GetEnvironmentVariable("EN_CN_LT_CANCELLATION_RACE_LABEL") ?? "fixed";
                File.WriteAllText(Path.Combine(traceDirectory, "screen-cancellation-race-" + label + ".json"),
                    JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            }
            return result;
        }
        finally
        {
            provider.ReleaseFirstCancellation.Set();
            if (coordinator is not null) await coordinator.DisposeAsync();
            provider.ReleaseFirstCancellation.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class BarrierProvider : IStreamingTranslationProvider, ITranslationProviderCapacity, ITranslationProviderResultQuality
    {
        private readonly ConcurrentDictionary<string, (TranslationRequestItem Item, Action<TranslationProviderItem> Completed)> _callbacks = new();
        private readonly TaskCompletionSource _bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _firstCancellationClaimed;
        private int _barrierArmed;
        internal readonly TaskCompletionSource<string> FirstCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim ReleaseFirstCancellation = new(false);
        internal readonly ConcurrentQueue<string> Starts = new();
        internal readonly ConcurrentQueue<object> Trace = new();
        public string DisplayName => "Controlled cancellation publication barrier";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1000000;
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        internal Task WaitBothStarted() => _bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        internal void ArmCancellationBarrier()
        {
            Trace.Enqueue(new { phase = "cancellation_barrier_armed" });
            Volatile.Write(ref _barrierArmed, 1);
        }
        internal void EmitLate(string text)
        {
            var entry = _callbacks[text];
            Trace.Enqueue(new { phase = "late_callback", source = text });
            entry.Completed(new(entry.Item.Id, "过时译文", TranslationResultQuality.MachineDraft));
        }
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
            => TranslateStreamingAsync(items, settings, progress, null, cancellationToken);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var item = Assert.Single(items);
            Assert.NotNull(itemCompleted);
            _callbacks[item.Text] = (item, itemCompleted!);
            using var registration = cancellationToken.Register(() =>
            {
                Trace.Enqueue(new { phase = "cancel_callback_entered", source = item.Text });
                if (Volatile.Read(ref _barrierArmed) != 0
                    && Interlocked.CompareExchange(ref _firstCancellationClaimed, 1, 0) == 0)
                {
                    FirstCancellation.TrySetResult(item.Text);
                    if (!ReleaseFirstCancellation.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Cancellation test barrier was not released");
                }
                Trace.Enqueue(new { phase = "cancel_callback_released", source = item.Text });
            });
            Starts.Enqueue(item.Text);
            Trace.Enqueue(new { phase = "provider_started", source = item.Text });
            if (_callbacks.Count == 2) _bothStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new Dictionary<string, string>();
        }
    }
}
