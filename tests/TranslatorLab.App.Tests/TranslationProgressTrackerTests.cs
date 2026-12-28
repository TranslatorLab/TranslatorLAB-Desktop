using System.Reflection;

namespace TranslatorLab.App.Tests;

public sealed class TranslationProgressTrackerTests
{
    [Fact]
    public void InitialCacheCountsOnlyAfterDiscoveryAndDoesNotIncreaseSessionSpeed()
    {
        var cache = NewCache();
        Publish(cache, "Cached draft", TranslationResultQuality.MachineDraft);
        Publish(cache, "Cached final", TranslationResultQuality.CodexFinal);
        Publish(cache, "No longer in catalog", TranslationResultQuality.CodexFinal);
        var clock = new ManualClock();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN", clock);
        Assert.Equal(0, tracker.Snapshot.TotalKnownLines);
        tracker.Observe("dialogue", "", "Cached draft");
        tracker.Observe("dialogue", "", "Cached final");
        tracker.Observe("dialogue", "", "Missing");
        tracker.MarkCatalogInitialized();
        clock.Advance(10);
        var snapshot = tracker.Snapshot;
        Assert.Equal(3, snapshot.TotalKnownLines);
        Assert.Equal(2, snapshot.TranslatedLines);
        Assert.Equal(1, snapshot.RefinedLines);
        Assert.True(snapshot.IsCatalogInitialized);
        Assert.Equal(0, snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(0, snapshot.SessionNewlyRefinedLines);
        Assert.Equal(0, snapshot.AverageLinesPerSecond);
        Assert.Equal(0, snapshot.AverageRefinementLinesPerSecond);
        Assert.Equal(100d * 2 / 3, snapshot.CompletionPercent);
    }

    [Fact]
    public void DraftThenRefinementAndRetriesEachCountOnlyOnce()
    {
        var cache = NewCache();
        var clock = new ManualClock();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN", clock);
        tracker.Observe("dialogue", "", "New line");
        Publish(cache, "New line", TranslationResultQuality.MachineDraft);
        Assert.Equal(1, tracker.Snapshot.TranslatedLines);
        Assert.Equal(0, tracker.Snapshot.RefinedLines);
        Assert.Equal(1, tracker.Snapshot.SessionNewlyTranslatedLines);
        Publish(cache, "New line", TranslationResultQuality.CodexFinal, "Polished translation");
        Publish(cache, "New line", TranslationResultQuality.CodexFinal, "Another final", replace: true);
        Publish(cache, "New line", TranslationResultQuality.MachineDraft, "Late draft");
        tracker.Observe("dialogue", "", "New line");
        clock.Advance(4);
        var snapshot = tracker.Snapshot;
        Assert.Equal(1, snapshot.TotalKnownLines);
        Assert.Equal(1, snapshot.TranslatedLines);
        Assert.Equal(1, snapshot.RefinedLines);
        Assert.Equal(1, snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(1, snapshot.SessionNewlyRefinedLines);
        Assert.Equal(0.25, snapshot.AverageLinesPerSecond);
        Assert.Equal(0.25, snapshot.AverageRefinementLinesPerSecond);
        Assert.Equal(100, snapshot.CompletionPercent);
        Assert.Equal(100, snapshot.RefinementPercent);
    }

    [Fact]
    public void StartupDraftUpgradeOnlyIncreasesRefinementThroughput()
    {
        var cache = NewCache();
        Publish(cache, "Existing draft", TranslationResultQuality.MachineDraft);
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        tracker.Observe("dialogue", "", "Existing draft");
        Publish(cache, "Existing draft", TranslationResultQuality.CodexFinal);
        Assert.Equal(0, tracker.Snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(1, tracker.Snapshot.SessionNewlyRefinedLines);
        using var restarted = new TranslationProgressTracker(cache, "en", "zh-CN");
        restarted.Observe("dialogue", "", "Existing draft");
        Publish(cache, "Existing draft", TranslationResultQuality.CodexFinal, "Rewrite", replace: true);
        Assert.Equal(1, restarted.Snapshot.RefinedLines);
        Assert.Equal(0, restarted.Snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(0, restarted.Snapshot.SessionNewlyRefinedLines);
    }

    [Fact]
    public void ContextualDialogueStaysSeparateWhileNamesUseExistingGlobalIdentity()
    {
        var cache = NewCache();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        tracker.Observe("dialogue", "door", "Open");
        tracker.Observe("dialogue", "inventory", "Open");
        tracker.Observe("ui", "door", "Open");
        tracker.Observe("name", "scene one", "Anna");
        tracker.Observe("name", "scene two", "Anna");
        cache.Publish("en", "zh-CN", "dialogue", "door", "Open", "打开", TranslationResultQuality.MachineDraft, false);
        cache.Set("en", "zh-CN", "name", "scene one", "Anna", "安娜");
        Assert.Equal(4, tracker.Snapshot.TotalKnownLines);
        Assert.Equal(2, tracker.Snapshot.TranslatedLines);
        Assert.Equal(1, tracker.Snapshot.RefinedLines);
    }

    [Fact]
    public void LanguagePairsCannotContributeEachOthersCacheOrEvents()
    {
        var cache = NewCache();
        cache.Set("en", "ja", "dialogue", "First", "一");
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        tracker.Observe("dialogue", "", "First");
        cache.Set("en", "ko", "dialogue", "First", "하나");
        Assert.Equal(1, tracker.Snapshot.TotalKnownLines);
        Assert.Equal(0, tracker.Snapshot.TranslatedLines);
        Assert.Equal(0, tracker.Snapshot.SessionNewlyTranslatedLines);
    }

    [Fact]
    public void SharedUiCountsOnlyDiscoveredLabelsAndNeverCountsAsNewTranslation()
    {
        var cache = NewCache();
        cache.InstallSharedUi("en", "zh-CN");
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        Assert.Equal(0, tracker.Snapshot.TotalKnownLines);
        tracker.Observe("ui", "menu:main", "Load");
        var snapshot = tracker.Snapshot;
        Assert.Equal(1, snapshot.TotalKnownLines);
        Assert.Equal(1, snapshot.TranslatedLines);
        Assert.Equal(1, snapshot.RefinedLines);
        Assert.Equal(0, snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(0, snapshot.SessionNewlyRefinedLines);
    }

    [Fact]
    public void DynamicDiscoveryExpandsDenominatorWithoutTreatingFailuresAsTranslations()
    {
        var cache = NewCache();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        tracker.Observe("dialogue", "", "First");
        Publish(cache, "First", TranslationResultQuality.CodexFinal);
        tracker.MarkCatalogInitialized();
        Assert.Equal(100, tracker.Snapshot.CompletionPercent);
        tracker.Observe("dialogue", "", "Failed request");
        Assert.Equal(2, tracker.Snapshot.TotalKnownLines);
        Assert.Equal(50, tracker.Snapshot.CompletionPercent);
        Publish(cache, "Failed request", TranslationResultQuality.MachineDraft, " ");
        Assert.Equal(1, tracker.Snapshot.TranslatedLines);
        Publish(cache, "Failed request", TranslationResultQuality.MachineDraft, "Valid retry", replace: true);
        Assert.Equal(2, tracker.Snapshot.TranslatedLines);
        Assert.Equal(2, tracker.Snapshot.SessionNewlyTranslatedLines);
    }

    [Fact]
    public void PublicationBeforeDiscoveryIsCountedOnceWhenThatIdentityIsObserved()
    {
        var cache = NewCache();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        Publish(cache, "Arrived first", TranslationResultQuality.CodexFinal);
        Assert.Equal(0, tracker.Snapshot.TranslatedLines);
        tracker.Observe("dialogue", "", "Arrived first");
        tracker.Observe("dialogue", "", "Arrived first");
        Assert.Equal(1, tracker.Snapshot.TotalKnownLines);
        Assert.Equal(1, tracker.Snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(1, tracker.Snapshot.SessionNewlyRefinedLines);
    }

    [Fact]
    public void RemovalUpdatesCurrentCompletionWithoutRecountingRetryThroughput()
    {
        var cache = NewCache();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        tracker.Observe("dialogue", "", "Repair");
        Publish(cache, "Repair", TranslationResultQuality.CodexFinal);
        cache.Remove("en", "zh-CN", "dialogue", "", "Repair");
        Assert.Equal(0, tracker.Snapshot.TranslatedLines);
        Publish(cache, "Repair", TranslationResultQuality.CodexFinal);
        Assert.Equal(1, tracker.Snapshot.TranslatedLines);
        Assert.Equal(1, tracker.Snapshot.SessionNewlyTranslatedLines);
        Assert.Equal(1, tracker.Snapshot.SessionNewlyRefinedLines);
    }

    [Fact]
    public async Task SnapshotsDoNotEnumerateOrLockTheCache()
    {
        var cache = NewCache();
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        tracker.Observe("dialogue", "", "First");
        var gate = typeof(TranslationCache).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // A saturated pool can queue the reader behind the thread holding the lock.
        // Give both sides dedicated threads and prove the lock covers the actual read.
        var blocker = Task.Factory.StartNew(() =>
        {
            lock (gate)
            {
                held.Set();
                return release.Wait(TimeSpan.FromSeconds(5));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(2)));
            var reader = Task.Factory.StartNew(() => tracker.Snapshot, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var snapshot = await reader.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, snapshot.TotalKnownLines);
        }
        finally
        {
            release.Set();
            Assert.True(await blocker);
        }
    }

    [Fact]
    public void StopFreezesElapsedAndCounts()
    {
        var cache = NewCache();
        var clock = new ManualClock();
        var tracker = new TranslationProgressTracker(cache, "en", "zh-CN", clock);
        tracker.Observe("dialogue", "", "First");
        Publish(cache, "First", TranslationResultQuality.CodexFinal);
        clock.Advance(2);
        tracker.Dispose();
        var stopped = tracker.Snapshot;
        clock.Advance(20);
        tracker.Observe("dialogue", "", "Late");
        Publish(cache, "Late", TranslationResultQuality.CodexFinal);
        Assert.Equal(stopped, tracker.Snapshot);
        Assert.Equal(2, stopped.SessionElapsedSeconds);
        Assert.Equal(0.5, stopped.AverageLinesPerSecond);
    }

    [Fact]
    public void EmptyUninitializedCatalogHasNoNaNOrInfinity()
    {
        using var tracker = new TranslationProgressTracker(NewCache(), "en", "zh-CN", new ManualClock());
        tracker.Observe("dialogue", "", "\r\n ");
        Assert.False(tracker.Snapshot.IsCatalogInitialized);
        Assert.Equal(0, tracker.Snapshot.TotalKnownLines);
        Assert.Equal(0, tracker.Snapshot.CompletionPercent);
        Assert.Equal(0, tracker.Snapshot.AverageLinesPerSecond);
        tracker.MarkCatalogInitialized();
        Assert.True(tracker.Snapshot.IsCatalogInitialized);
    }

    private static TranslationCache NewCache() => new(Path.Combine(Path.GetTempPath(), "translation-progress-" + Guid.NewGuid().ToString("N"), "translations.json"));
    private static void Publish(TranslationCache cache, string source, TranslationResultQuality quality,
        string translation = "Valid translation", bool replace = false) =>
        cache.Publish("en", "zh-CN", "dialogue", "", source, translation, quality, replace);

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(double seconds) => _ticks += (long)(seconds * TimeSpan.TicksPerSecond);
    }
}
