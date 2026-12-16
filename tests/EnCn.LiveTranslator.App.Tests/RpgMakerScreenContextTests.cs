using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RpgMakerScreenContextTests
{
    private static BridgeRuntimeTextObservation Row(string text, int command, string kind = "dialogue")
    {
        var location = $"rpgm:Map001.json:event/13/page/0/list/{command}:" + (kind == "menu" ? "choice/0" : "dialogue");
        return new(command.ToString(), kind, text, location, location, location, "", ConnectionId: "game");
    }
    private static BridgeRuntimeScreenObservation Screen(long revision, params BridgeRuntimeTextObservation[] rows)
        => new("rpgm:session:" + revision, revision, rows, "game");
    private static TranslationRequestItem Item(BridgeRuntimeTextObservation row)
        => new(row.MessageId, row.Kind, row.Text, NodeId: "runtime-template:" + row.Location);

    [Fact]
    public void EveryLineGetsTheCompleteActualPageAndThePageIsNotItsOwnHistory()
    {
        var store = new GameTranslationContextStore();
        var first = Row("I can't imagine wanting", 1);
        var second = Row("to go in there anyway.", 2);
        var option = Row("Stay outside", 3, "menu");
        store.ObserveScreen(Screen(1, first, second, option));
        var before = store.Resolve(Item(first));
        var after = store.Resolve(Item(second));
        Assert.Equal("I can't imagine wanting to go in there anyway.", before.Utterance);
        Assert.Equal(before.Utterance, after.Utterance);
        Assert.Empty(before.Previous);
        Assert.Empty(after.Previous);
        Assert.Equal(second.Text, before.Following);
        Assert.Equal(option.Text, after.Related);
        Assert.Equal(first.Text, Item(first).Text);
        Assert.Equal(second.Text, Item(second).Text);
    }

    [Fact]
    public void SamePageUpdatesReplaceTheirHistoryEntryInsteadOfAppendingEveryFragment()
    {
        var store = new GameTranslationContextStore();
        var first = Row("First part", 1);
        var second = Row("Second part", 2);
        var third = Row("Third part", 3);
        store.ObserveScreen(Screen(1, first, second));
        store.ObserveScreen(Screen(2, first, second, third) with { ScreenId = "rpgm:session:1" });
        var next = Row("Next page", 8);
        store.ObserveScreen(Screen(3, next));
        Assert.Equal("First part Second part Third part", store.Resolve(Item(next)).Previous);
        Assert.Equal("First part Second part Third part", store.Resolve(Item(third)).Utterance);
    }

    [Fact]
    public void VerifiedCatalogAliasIncludesWholePageAndCannotMatchAnotherSourceOrText()
    {
        var store = new GameTranslationContextStore();
        const string node = "$.events[1].pages[0].list[1].parameters[0]";
        const string source = "www/data/Map001.json";
        var first = Row("I can't imagine wanting", 1) with { NodeId = node, BranchPath = source };
        var second = Row("to go in there anyway.", 2);
        store.ObserveScreen(Screen(1, first, second));
        var promoted = new TranslationRequestItem("promoted", "dialogue", first.Text,
            NodeId: "focused-catalog:" + node, BranchPath: source);
        Assert.Equal("I can't imagine wanting to go in there anyway.", store.Resolve(promoted).Utterance);
        Assert.Equal(first.Text, store.Resolve(promoted with { BranchPath = "www/data/Map002.json" }).Utterance);
        Assert.Equal("Different text", store.Resolve(promoted with { Text = "Different text" }).Utterance);
        Assert.Equal(first.Text, store.Resolve(promoted with { NodeId = "focused-catalog:unverified" }).Utterance);
    }

    [Fact]
    public void LongPrecedingLineCannotConsumeTheCurrentLineReferenceBudget()
    {
        var store = new GameTranslationContextStore();
        var current = Row("Current fragment remains included", 2);
        store.ObserveScreen(Screen(1, Row(new string('a', 1200), 1), current, Row(new string('b', 1200), 3)));
        var context = store.Resolve(Item(current));
        Assert.Contains(current.Text, context.Utterance);
        Assert.True(context.Utterance.Length <= GameTranslationContext.UtteranceCharacters);
        Assert.Equal(current.Text, Item(current).Text);
    }

    [Fact]
    public void RetainingCurrentHistoryDoesNotDuplicateThePageOnAnUpdatedSnapshot()
    {
        var store = new GameTranslationContextStore();
        var first = Row("First part", 1);
        var second = Row("Second part", 2);
        store.ObserveScreen(Screen(1, first, second));
        store.ClearPlaybackHistory(retainCurrent: true);
        store.ObserveScreen(Screen(2, first, second) with { ScreenId = "rpgm:session:1" });
        var next = Row("Next page", 8);
        store.ObserveScreen(Screen(3, next));
        Assert.Equal("First part Second part", store.Resolve(Item(next)).Previous);
    }

    [Fact]
    public void StaleSnapshotCannotReplaceCurrentPageReferences()
    {
        var store = new GameTranslationContextStore();
        var first = Row("Old page", 1);
        var current = Row("Current page", 10);
        store.ObserveScreen(Screen(1, first));
        store.ObserveScreen(Screen(3, current));
        store.ObserveScreen(Screen(2, Row("Stale future", 20)));
        var next = Row("Actual next page", 30);
        store.ObserveScreen(Screen(4, next));
        Assert.Equal("Old page\nCurrent page", store.Resolve(Item(next)).Previous);
        Assert.Empty(store.Resolve(Item(Row("Stale future", 20))).Previous);
    }

    [Fact]
    public void ClearDropsRelatedChoicesAndRollbackDropsAbandonedHistory()
    {
        var store = new GameTranslationContextStore();
        var original = Row("Original page", 1);
        store.ObserveScreen(Screen(1, original, Row("Old choice", 3, "menu")));
        store.ObserveScreen(Screen(2));
        var future = Row("Future page", 10);
        store.ObserveScreen(Screen(3, future));
        Assert.Empty(store.Resolve(Item(future)).Related);
        store.ObserveScreen(Screen(4, original));
        Assert.Empty(store.Resolve(Item(original)).Previous);
        Assert.Empty(store.Resolve(Item(original)).Related);
    }

    [Fact]
    public void NewConnectionCannotReuseOldPageReferences()
    {
        var store = new GameTranslationContextStore();
        var old = Row("Old session text", 1);
        store.ObserveScreen(Screen(50, old));
        var current = Row("New session text", 2);
        store.ObserveScreen(Screen(1, current) with { ConnectionId = "new-game" });
        Assert.Empty(store.Resolve(Item(current)).Previous);
        Assert.Empty(store.Resolve(Item(old)).Previous);
        Assert.Equal(current.Text, store.Resolve(Item(current)).Utterance);
    }

    [Fact]
    public async Task ExistingLookaheadOwnerUsesPageReferencesWhenPromotedToCurrent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rpgm-promoted-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cache = new TranslationCache(Path.Combine(directory, "translations.json"));
            var provider = new RecordingProvider { BlockedText = "Hold the worker" };
            var settings = new AppSettings { SourceLanguage = "auto", TargetLanguage = "zh-CN",
                PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt2" };
            await using var coordinator = new TranslationCoordinator(cache, provider, settings);
            var blocker = coordinator.RequestAsync("dialogue", provider.BlockedText,
                priority: TranslationCoordinator.RequestPriority.Live);
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            const string source = "www/data/Map001.json";
            const string node = "$.events[1].pages[0].list[1].parameters[0]";
            var first = Row("I can't imagine wanting", 1) with { NodeId = node, BranchPath = source };
            var second = Row("to go in there anyway.", 2);
            var lookahead = coordinator.RequestAsync(first.Kind, first.Text, first.Context,
                nodeId: "focused-catalog:" + node, branchPath: source,
                priority: TranslationCoordinator.RequestPriority.Lookahead);
            coordinator.ObserveGameScreen(Screen(1, first, second));
            var current = coordinator.RequestAsync(first.Kind, first.Text, first.Context,
                nodeId: "runtime-template:" + first.Location, branchPath: source,
                priority: TranslationCoordinator.RequestPriority.Live);
            provider.Release.TrySetResult();
            await Task.WhenAll(blocker, lookahead, current).WaitAsync(TimeSpan.FromSeconds(8));
            var submitted = Assert.Single(provider.Items.Where(item => item.Text == first.Text));
            Assert.Equal("focused-catalog:" + node, submitted.NodeId);
            Assert.Equal("I can't imagine wanting to go in there anyway.", submitted.GameContext!.Utterance);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ProductionCoordinatorSubmitsOriginalLinesWithWholePageReferencesAndOriginalCacheKeys()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rpgm-page-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cache = new TranslationCache(Path.Combine(directory, "translations.json"));
            var provider = new RecordingProvider();
            var settings = new AppSettings { SourceLanguage = "auto", TargetLanguage = "zh-CN",
                PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt2" };
            await using var coordinator = new TranslationCoordinator(cache, provider, settings);
            var rows = new[] { Row("I can't imagine wanting", 1), Row("to go in there anyway.", 2) };
            coordinator.ObserveGameScreen(Screen(1, rows));
            var results = await Task.WhenAll(rows.Select(row => coordinator.RequestAsync(row.Kind, row.Text,
                row.Context, nodeId: "runtime-template:" + row.Location,
                priority: TranslationCoordinator.RequestPriority.Live))).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.All(results, Assert.NotNull);
            Assert.Equal(rows.Select(row => row.Text).Order(), provider.Items.Select(item => item.Text).Order());
            Assert.All(provider.Items, item => Assert.Equal("I can't imagine wanting to go in there anyway.", item.GameContext!.Utterance));
            foreach (var row in rows)
                Assert.True(cache.TryGet("auto", "zh-CN", row.Kind, row.Context, row.Text, out _));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class RecordingProvider : ITranslationProvider, ITranslationProviderResultQuality, ITranslationProviderCapacity
    {
        internal readonly System.Collections.Concurrent.ConcurrentBag<TranslationRequestItem> Items = [];
        internal string BlockedText { get; init; } = "";
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1_000_000;
        public string DisplayName => "In-memory page context provider";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public async Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            foreach (var item in items) Items.Add(item);
            if (items.Any(item => item.Text == BlockedText))
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return items.ToDictionary(item => item.Id, item => "译文：" + item.Text);
        }
    }
}
