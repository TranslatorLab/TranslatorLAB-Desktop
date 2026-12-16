using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace EnCn.LiveTranslator.App.Tests;

/// <summary>Real coordinator and compound provider; all leaf calls are offline gates.</summary>
public sealed class PlaybackPriorityAcceptanceTests
{
    [Theory]
    [InlineData((int)GameEngineKind.RenPy, false, false, false, 0)]
    [InlineData((int)GameEngineKind.RenPy, false, true, true, 0)]
    [InlineData((int)GameEngineKind.UnityMono, false, false, false, 48)]
    [InlineData((int)GameEngineKind.UnityMono, false, true, false, 10)]
    [InlineData((int)GameEngineKind.UnityMono, false, true, true, 0)]
    [InlineData((int)GameEngineKind.RpgMakerMv, true, false, false, 0)]
    public void ColdCatalogAdmissionWaitsForRenPyFocusAndStopsAfterTrustedPlayback(
        int engine, bool waiting, bool observed, bool suspended, int expected) =>
        Assert.Equal(expected, TranslationRuntime.CatalogRequestLimit((GameEngineKind)engine, waiting, observed, suspended));

    

    

    [Fact]
    public async Task ExactCurrentOverlapRetainsClaimedWorkAcrossAnchorAndDoesNotDuplicateCalls()
    {
        using var files = new FixtureFiles();
        var leaf = new GateLeaf("Codex CLI", "当前成品", _ => true);
        await using var coordinator = Coordinator(files.Cache(), leaf);
        var background = Request(coordinator, "Shared current", TranslationCoordinator.RequestPriority.Background);
        await WaitUntil(() => leaf.Started.Contains("Shared current"));
        var visible = Request(coordinator, "Shared current", TranslationCoordinator.RequestPriority.Live, 1);
        Assert.Same(background, visible);
        coordinator.SuspendColdBackground();
        coordinator.AdvanceFocusGeneration(1, [coordinator.TextId("dialogue", "Shared current", "scene")]);
        Assert.Empty(leaf.Cancelled);
        leaf.Release.TrySetResult();
        Assert.Equal("当前成品", await visible.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("当前成品", await background);
        Assert.Single(leaf.Started);
        Assert.Empty(leaf.Cancelled);
    }

    

    [Fact]
    public void PredictedRouteDoesNotBypassFastForwardOrLagButOrdinaryOverlapKeepsItsGeneration()
    {
        var batch = new CatalogSourceBatch("game/story.rpy", []);
        var old = new TranslationRuntime.RuntimeFocusCursor(batch.Source, 0, true);
        Assert.False(TranslationRuntime.RequiresNewFocusGeneration(old, new(batch, 1, true), followsPrediction: true));
        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(old, new(batch, 10, true), followsPrediction: true));
        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(old with { Ordinal = 9 }, new(batch, 10, true),
            translationFrontierOrdinal: 0, followsPrediction: true));
        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(old with { Ordinal = 9 }, new(batch, 8, true), followsPrediction: true));
        Assert.False(TranslationRuntime.RequiresNewFocusGeneration(old,
            new(new CatalogSourceBatch("game/next.rpy", []), 0, true), followsPrediction: true));
    }

    [Theory]
    [InlineData((int)GameEngineKind.RenPy, false, true, false, true)]
    [InlineData((int)GameEngineKind.RenPy, false, false, true, true)]
    [InlineData((int)GameEngineKind.UnityMono, false, true, false, false)]
    [InlineData((int)GameEngineKind.UnityMono, false, true, true, true)]
    [InlineData((int)GameEngineKind.UnityMono, true, false, false, true)]
    public void RenPyHistoricalMissesAndLateSkippedScreenFlushesDoNotBecomeLiveRequests(
        int engine, bool settling, bool first, bool observed, bool historyOnly) =>
        Assert.Equal(historyOnly, TranslationRuntime.RuntimeMissesAreHistoryOnly((GameEngineKind)engine, settling, first, observed));

    private static AppSettings Settings() => new() { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
    private static TranslationCoordinator Coordinator(TranslationCache cache, ITranslationProvider provider) =>
        new(cache, provider, Settings(), minimumRequestInterval: TimeSpan.Zero);
    private static Task<string?> Request(TranslationCoordinator coordinator, string text, TranslationCoordinator.RequestPriority priority,
        long generation = 0) => coordinator.RequestAsync("dialogue", text, "scene", priority: priority, focusGeneration: generation);
    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static async Task WaitUntil(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, limit.Token);
    }

    private sealed class GateLeaf(string name, string translation, Func<string, bool> blocked) : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private int _active;
        public string DisplayName => name;
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public ConcurrentQueue<string> Started { get; } = new();
        public ConcurrentQueue<string> Cancelled { get; } = new();
        public ConcurrentQueue<string> Completed { get; } = new();
        public int ActiveCalls => Volatile.Read(ref _active);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            TranslateStreamingAsync(items, settings, progress, null, cancellationToken);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted, CancellationToken cancellationToken)
        {
            var item = Assert.Single(items);
            Interlocked.Increment(ref _active);
            Started.Enqueue(item.Text);
            try
            {
                if (blocked(item.Text)) await Release.Task.WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                itemCompleted?.Invoke(new(item.Id, translation));
                Completed.Enqueue(item.Text);
                return new Dictionary<string, string>();
            }
            catch (OperationCanceledException) { Cancelled.Enqueue(item.Text); throw; }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class FixtureFiles : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "playback-priority-" + Guid.NewGuid().ToString("N"));
        public FixtureFiles() => Directory.CreateDirectory(_directory);
        public TranslationCache Cache() => new(Path.Combine(_directory, "translations.json"));
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
