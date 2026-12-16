using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class GameTranslationContextTests
{
    private static BridgeRuntimeTextObservation At(string text, string node, string connection = "game", string kind = "dialogue")
        => new(node, kind, text, "label:scene", node, node, "game/script.rpy", true, connection);
    private static TranslationRequestItem Item(string id, string text, string node, string speaker = "")
        => new(id, "dialogue", text, SpeakerDisplay: speaker, NodeId: node);

    [Fact]
    public void CurrentNodeGetsEightActualPrecedingLinesAndNeverTheCurrentLine()
    {
        var store = new GameTranslationContextStore();
        for (var i = 0; i < 5; i++) store.Observe(At("Source " + i, "script.rpy:" + i));
        var context = store.Resolve(Item("r", "Source 4", "script.rpy:4", "Victoria"));
        Assert.Equal("Source 0\nSource 1\nSource 2\nSource 3", context.Previous);
        Assert.Equal("Victoria", context.Speaker);
        Assert.DoesNotContain("Source 4", context.Previous);
        Assert.Empty(store.Resolve(Item("r", "Unobserved source", "script.rpy:99")).Previous);
    }

    [Fact]
    public void ControlTagsAndVariablesAreNotUploadedAsContextCode()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("{b}Hello{/b}, [player]!", "a"));
        store.Observe(At("Next", "b"));
        var context = store.Resolve(Item("r", "Next", "b", "{color=#f00}Victoria{/color}"));
        Assert.Equal("Hello , !", context.Previous);
        Assert.Equal("Victoria", context.Speaker);
        Assert.DoesNotContain("__RPT", context.Previous);
    }

    [Fact]
    public void MenusUseDialogueContextWithoutAddingOtherOptionsToHistory()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("Where shall we go?", "a"));
        store.Observe(At("Stay here", "b", kind: "menu"));
        store.Observe(At("Go home", "c", kind: "menu"));
        store.Observe(At("All right.", "d"));
        Assert.Equal("Where shall we go?", store.Resolve(Item("r", "All right.", "d")).Previous);
    }

    [Fact]
    public void PredictionSuppliesOnlyEarlierReachableDialogueAndStopsAtCandidateBranches()
    {
        var store = new GameTranslationContextStore();
        var anchor = At("Anchor", "a");
        store.Observe(anchor);
        store.Observe(new BridgeRoutePrediction(anchor, [
            new("dialogue", "First future", NodeId: "b"),
            new("menu", "Option", NodeId: "c"),
            new("dialogue", "Second future", NodeId: "d"),
            new("dialogue", "Possible branch", NodeId: "e", Confidence: "candidate"),
            new("dialogue", "After uncertain branch", NodeId: "f")], false, "static"));
        Assert.Equal("Anchor", store.Resolve(Item("b", "First future", "focused-catalog:b")).Previous);
        Assert.Equal("Anchor\nFirst future", store.Resolve(Item("d", "Second future", "d")).Previous);
        Assert.Empty(store.Resolve(Item("e", "Possible branch", "e")).Previous);
        Assert.Empty(store.Resolve(Item("f", "After uncertain branch", "f")).Previous);
    }

    [Fact]
    public void OldPredictionsAndPreviousConnectionsCannotContaminateNewProgress()
    {
        var store = new GameTranslationContextStore();
        var old = At("Old", "a");
        store.Observe(old);
        store.Observe(At("Current", "b"));
        store.Observe(new BridgeRoutePrediction(old, [new("dialogue", "Stale future", NodeId: "z")], false, "static"));
        Assert.Empty(store.Resolve(Item("r", "Stale future", "z")).Previous);
        store.Observe(At("New game", "c", "new-connection"));
        Assert.Empty(store.Resolve(Item("r", "New game", "c")).Previous);
        Assert.Empty(store.Resolve(Item("r", "Current", "b")).Previous);
    }

    [Fact]
    public void RollbackDoesNotCarryFutureDialogueIntoTheReturnedScene()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("Earlier", "a"));
        store.Observe(At("Future", "b"));
        store.Observe(At("Earlier", "a"));
        store.Observe(At("Different continuation", "c"));
        Assert.Equal("Earlier", store.Resolve(Item("r", "Different continuation", "c")).Previous);
    }

    [Fact]
    public void ReferenceHistoryIsBoundedAndEvictsOldNodes()
    {
        var store = new GameTranslationContextStore();
        for (var i = 0; i < 600; i++) store.Observe(At(new string('x', 2000) + i, "node:" + i));
        Assert.Empty(store.Resolve(Item("old", new string('x', 2000) + 1, "node:1")).Previous);
        var current = store.Resolve(Item("r", new string('x', 2000) + 599, "node:599", new string('s', 500)));
        Assert.InRange(current.Previous.Length, 1, GameTranslationContext.HistoryCharacters);
        Assert.Equal(64, current.Speaker.Length);
    }

    [Fact]
    public void SameSourceInDifferentContextsIsInferredSeparatelyAndRestoredById()
    {
        var plan = OfflineTextPlan.Create([
            Item("a", "That is fine.", "a") with { GameContext = new("We can leave.", "Victoria") },
            Item("b", "That is fine.", "b") with { GameContext = new("You damaged it.", "Victoria") },
            Item("c", "That is fine.", "c") with { GameContext = new("We can leave.", "Victoria") }
        ], multilingual: true, useGamePrompt: true);
        Assert.Equal(2, plan.Texts.Count);
        Assert.Equal(2, plan.GameContexts.Count);
        var restored = plan.Restore(["这样就行。", "没关系。"]);
        Assert.Equal(restored["a"], restored["c"]);
        Assert.NotEqual(restored["a"], restored["b"]);
    }

    [Fact]
    public void BrowserAndOpusPlansRemainNeutralWithTextOnlyDeduplication()
    {
        var plan = OfflineTextPlan.Create([
            new("a", "browser", "Hello."), new("b", "browser", "Hello.", GameContext: new("Ignored"))
        ], multilingual: true);
        Assert.Single(plan.Texts);
        Assert.Empty(plan.GameContexts);
        Assert.Equal(2, plan.Restore(["你好。"]).Count);
    }

    [Fact]
    public void EveryProtectedFragmentKeepsItsOwnContextAndRestoresTheOriginalMarkup()
    {
        var protectedText = RenPyTextProtector.Protect("Hello, [player]!\nGoodbye.");
        var plan = OfflineTextPlan.Create([new("a", "dialogue", protectedText.Text,
            ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix, GameContext: new("Before this.", "Victoria"))],
            multilingual: true, useGamePrompt: true);
        Assert.Equal(2, plan.GameContexts.Count);
        Assert.All(plan.GameContexts, context => Assert.Equal("Before this.", context.Previous));
        var restored = RenPyTextProtector.Restore(plan.Restore(["你好，", "再见。"]) ["a"], protectedText);
        Assert.Equal("你好， [player]!\n再见。", restored);
    }

    [Fact]
    public void GeneralProviderSerializationDoesNotAddEmptyGameMetadata()
    {
        var item = new TranslationRequestItem("a", "dialogue", "Hello.");
        Assert.DoesNotContain("GameContext", System.Text.Json.JsonSerializer.Serialize(item));
    }

    [Theory]
    [InlineData("hy-mt2", true)]
    [InlineData("opus-en-zh", false)]
    public async Task CoordinatorCarriesObservedContextAlongsideProtectedTextOnlyForHy(string model, bool contextual)
    {
        var directory = Path.Combine(Path.GetTempPath(), "game-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings { PrimaryTranslationEngine = "offline", OfflineTranslationModel = model };
            var provider = new CaptureProvider();
            await using var coordinator = new TranslationCoordinator(new TranslationCache(Path.Combine(directory, "cache.json")),
                provider, settings);
            coordinator.ObserveGameContext(At("Before this.", "a"));
            coordinator.ObserveGameContext(At("Hello, [player]!", "b"));
            var result = await coordinator.RequestAsync("dialogue", "Hello, [player]!", nodeId: "runtime-template:b",
                speakerDisplay: "Victoria", priority: TranslationCoordinator.RequestPriority.Live).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(result);
            var request = Assert.Single(provider.Items);
            Assert.DoesNotContain("[player]", request.Text);
            if (contextual)
            {
                Assert.NotNull(request.GameContext);
                Assert.Equal("Before this.", request.GameContext.Previous);
                Assert.Equal("Victoria", request.GameContext.Speaker);
            }
            else Assert.Null(request.GameContext);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class CaptureProvider : ITranslationProvider, ITranslationProviderResultQuality
    {
        internal TranslationRequestItem[] Items = [];
        public string DisplayName => "Isolated context probe";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Items = items.ToArray();
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id,
                item => item.Text.Replace("Hello,", "你好，")));
        }
    }
}
