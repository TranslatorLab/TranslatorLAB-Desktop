using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ContextContinuationTests
{
    private static BridgeRuntimeTextObservation At(string text, string node, string kind = "dialogue", string speaker = "") =>
        new(node, kind, text, "scene", node, node, "current", kind != "ui", "session", SpeakerDisplay: speaker);
    private static TranslationRequestItem Item(string text, string node, string kind = "dialogue") => new("id", kind, text, NodeId: node);

    [Fact]
    public void UiAndChoicesReceiveActualConversationAndSiblingLabelsWithoutTreatingChoicesAsEvents()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("Would you like to stay?", "ask", speaker: "Anna"));
        store.Observe(At("Stay", "menu#menu:0", "menu"));
        store.Observe(At("Leave", "menu#menu:1", "menu"));
        var choice = store.Resolve(Item("Stay", "menu#menu:0", "menu"));
        Assert.Equal("Anna: Would you like to stay?", choice.Previous);
        Assert.Equal("Leave", choice.Related);
        Assert.DoesNotContain("Leave", choice.Previous);
        store.Observe(At("Train agility", "action", "ui"));
        var action = store.Resolve(Item("Train agility", "action", "ui"));
        Assert.Equal(choice.Previous, action.Previous);
        Assert.Contains("Stay", action.Related);
    }

    [Fact]
    public void RealPlaybackReplacesForecastInsteadOfErasingContextWhenTheirHistoriesDiffer()
    {
        var store = new GameTranslationContextStore();
        var anchor = At("Start", "a"); store.Observe(anchor);
        store.Observe(new BridgeRoutePrediction(anchor, [new("dialogue", "Forecast line", NodeId: "b"),
            new("dialogue", "Actual target", NodeId: "c")], false, "complete"));
        Assert.Contains("Forecast line", store.Resolve(Item("Actual target", "c")).Previous);
        store.Observe(At("Different actual line", "x", speaker: "Anna"));
        store.Observe(At("Actual target", "c"));
        var context = store.Resolve(Item("Actual target", "c"));
        Assert.Contains("Anna: Different actual line", context.Previous);
        Assert.DoesNotContain("Forecast line", context.Previous);
    }

    [Fact]
    public void LongContinuationCannotEvictTheActiveSentencesRealHistory()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("Earlier actual line", "before"));
        var anchor = At("Current", "a"); store.Observe(anchor);
        for (var page = 0; page < 24; page++)
            store.Observe(new BridgeRoutePrediction(anchor, Enumerable.Range(page * 30, 30)
                .Select(i => new RoutePredictionEntry("dialogue", "Future " + i, NodeId: "n" + i)).ToArray(), true, "text_limit")
                { Page = page });
        store.Observe(anchor with { IsRouteAnchor = false });
        Assert.Equal("Earlier actual line", store.Resolve(Item("Current", "a")).Previous);
    }

    [Fact]
    public void SameNodeWithNewCaptureOccurrenceResetsPredictionAndRejectsTheOldPage()
    {
        var store = new GameTranslationContextStore();
        var first = At("Current", "a"); store.Observe(first);
        var repeated = first with { MessageId = "new-occurrence" }; store.Observe(repeated);
        store.Observe(new BridgeRoutePrediction(first, [new("dialogue", "Stale future", NodeId: "stale")], false, "complete"));
        Assert.Empty(store.Resolve(Item("Stale future", "stale")).Previous);
        store.Observe(new BridgeRoutePrediction(repeated, [new("dialogue", "New future", NodeId: "next")], false, "complete"));
        Assert.Equal("Current", store.Resolve(Item("New future", "next")).Previous);
    }

    [Fact]
    public void AdjacentPagesCarryOnlyEightStaticLinesAndRejectStaleOrOutOfOrderPages()
    {
        var store = new GameTranslationContextStore();
        var anchor = At("Anchor", "a"); store.Observe(anchor);
        var first = new BridgeRoutePrediction(anchor, Enumerable.Range(0, 30)
            .Select(i => new RoutePredictionEntry("dialogue", "Line " + i, NodeId: "n" + i, SpeakerDisplay: "Anna")).ToArray(), true, "text_limit");
        store.Observe(first);
        store.Observe(new BridgeRoutePrediction(anchor, [new("dialogue", "Next page", NodeId: "next")], false, "complete") { Page = 1 });
        var next = store.Resolve(Item("Next page", "next"));
        Assert.Equal(8, next.Previous.Split('\n').Length);
        Assert.StartsWith("Anna: Line 22", next.Previous);
        Assert.EndsWith("Anna: Line 29", next.Previous);
        store.Observe(first with { Page = 3, Entries = [new("dialogue", "Out of order", NodeId: "bad")] });
        Assert.Empty(store.Resolve(Item("Out of order", "bad")).Previous);
    }

    [Fact]
    public void InternallySplitMenuKeepsOtherReferencesWithoutRepeatingItsWholeCurrentSentence()
    {
        var source = "{b}Ask [name] to leave{/b}, then wait.";
        var protect = RenPyTextProtector.Protect(source);
        var context = new GameTranslationContext("Previous scene", "Anna", Related: "Take the keys.");
        var plan = OfflineTextPlan.Create([new("id", "menu", protect.Text,
            ProtectedPlaceholderPrefix: protect.PlaceholderPrefix, GameContext: context)], useGamePrompt: true);
        Assert.Equal(new[] { "Ask", "to leave", ", then wait." }, plan.Texts);
        Assert.All(plan.GameContexts, reference =>
        {
            Assert.Empty(reference.Utterance);
            Assert.Equal(context.Previous, reference.Previous);
            Assert.Equal(context.Speaker, reference.Speaker);
            Assert.Equal(context.Related, reference.Related);
        });
        Assert.Equal(source, RenPyTextProtector.Restore(plan.Restore(plan.Texts)["id"], protect));
    }

    [Fact]
    public void UnsplitMenuFragmentStillKeepsAnExplicitVisibleCompleteSentenceReference()
    {
        const string source = "{b}Ask{/b}";
        var protect = RenPyTextProtector.Protect(source);
        var whole = GameTranslationContext.Visible("{b}Ask [name] to leave{/b}, then wait.", 800);
        var context = new GameTranslationContext("Previous scene", "Anna", Related: "Take the keys.", Utterance: whole);
        var plan = OfflineTextPlan.Create([new("id", "menu", protect.Text,
            ProtectedPlaceholderPrefix: protect.PlaceholderPrefix, GameContext: context)], useGamePrompt: true);
        Assert.Equal("Ask", Assert.Single(plan.Texts));
        var reference = Assert.Single(plan.GameContexts);
        Assert.Equal(whole, reference.Utterance);
        Assert.Contains("then wait", reference.Utterance);
        Assert.DoesNotContain("[name]", reference.Utterance);
        Assert.DoesNotContain("{b}", reference.Utterance);
        Assert.DoesNotContain("__RPT", reference.Utterance);
        Assert.Equal(context.Previous, reference.Previous);
        Assert.Equal(context.Speaker, reference.Speaker);
        Assert.Equal(context.Related, reference.Related);
        Assert.Equal(source, RenPyTextProtector.Restore(plan.Restore(plan.Texts)["id"], protect));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("auto")]
    public void HyNamesAreReusableAtLocalQualityWithExactLanguageAndNameKind(string source)
    {
        var settings = new AppSettings { SourceLanguage = source };
        var cache = new TranslationCache(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        cache.Publish(source, "zh-CN", "name", "", "Anna", "安娜", TranslationResultQuality.MachineDraft, replaceEqualQuality: true);
        var terms = GameNameTerminology.Resolve(cache, settings, [new("id", "dialogue", "Anna is here.")]);
        Assert.Equal(new GameNameTerm("Anna", "安娜"), Assert.Single(terms));
    }

    [Fact]
    public void NamesMentionedOnlyInObservedSpeakerOrHistoryStillSupplyTerms()
    {
        var cache = new TranslationCache(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        foreach (var name in new[] { "Anna", "Alice" })
            cache.Publish("en", "zh-CN", "name", "", name, "已确认译名", TranslationResultQuality.MachineDraft, true);
        var item = new TranslationRequestItem("id", "dialogue", "All right.", GameContext: new("Alice: Are you sure?", "Anna"));
        var terms = GameNameTerminology.Resolve(cache, new AppSettings(), [item]);
        Assert.Equal(new[] { "Alice", "Anna" }, terms.Select(term => term.Source));
    }

    [Theory]
    [InlineData("ru", "zh-CN", "Анна", "安娜")]
    [InlineData("ja", "zh-CN", "アンナ", "安娜")]
    [InlineData("zh-CN", "en", "安娜", "Anna")]
    public void DeclaredNonLatinSpeakerUsesExactNameCacheWithoutGuessingOtherWords(string source, string target,
        string name, string translated)
    {
        var cache = new TranslationCache(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        cache.Publish(source, target, "name", "", name, translated, TranslationResultQuality.MachineDraft, true);
        var item = new TranslationRequestItem("id", "dialogue", "Short source", GameContext: new(Speaker: name));
        var terms = GameNameTerminology.Resolve(cache, new AppSettings { SourceLanguage = source, TargetLanguage = target }, [item]);
        Assert.Equal(new GameNameTerm(name, translated), Assert.Single(terms));
    }

    [Fact]
    public void QuickMenuControlsCannotEvictActualChoicePeersFromContext()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("What should we do?", "ask"));
        store.Observe(At("Stay", "m#menu:0", "menu"));
        store.Observe(At("Leave", "m#menu:1", "menu"));
        foreach (var label in new[] { "Back", "History", "Save", "Load", "Auto", "Skip", "Preferences", "Help", "Quit" })
            store.Observe(At(label, "ui:" + label, "ui"));
        var reference = store.Resolve(Item("Stay", "m#menu:0", "menu"));
        Assert.Equal("Leave", reference.Related);
        Assert.DoesNotContain("Save", reference.Related);
    }

    [Fact]
    public void NumericInteractionTemplatesKeepTheirObservedSceneReference()
    {
        var store = new GameTranslationContextStore();
        store.Observe(At("You can practice here.", "ask", speaker: "Anna"));
        store.Observe(At("Train for 10 minutes", "train", "ui"));
        var reference = store.Resolve(Item("Train for {0} minutes", "runtime-template:train", "ui"));
        Assert.Equal("Anna: You can practice here.", reference.Previous);
        Assert.DoesNotContain("{0}", reference.Utterance);
    }

    [Fact]
    public void ContinuationInboxRequiresRequestedPageAndKeepsOriginalMediaWindow()
    {
        var inbox = new RuntimeRoutePredictionInbox(); var now = DateTimeOffset.UtcNow; var anchor = At("Anchor", "a");
        var media = new RouteMediaEntry("image:images/scene.webp", "images/scene.webp", "image", "a", "current", 0);
        var first = new BridgeRoutePrediction(anchor, [new("dialogue", "Next", NodeId: "b")], true, "text_limit")
            { Cursor = "opaque-first", Media = [media] };
        inbox.ObserveAnchor(anchor, now); Assert.True(inbox.Offer(first));
        var forged = first with { Page = 1, RequestId = "not-requested" };
        Assert.False(inbox.Offer(forged));
        Assert.True(inbox.TryContinue(first, now, out var request));
        Assert.False(inbox.TryContinue(first, now.AddMilliseconds(50), out _));
        var second = first with { Page = request.Page, RequestId = request.Id, Cursor = "", Media = [],
            Entries = [new("dialogue", "Later", NodeId: "c")] };
        Assert.False(inbox.Offer(second with { RequestId = "stale" }));
        Assert.True(inbox.Offer(second)); Assert.False(inbox.Offer(second));
        var snapshot = inbox.Match([new(anchor.Kind, anchor.Text, anchor.Context, anchor.Location)], now)!;
        Assert.Equal(media, Assert.Single(snapshot.Prediction!.Media));
        Assert.False(inbox.TryContinue(snapshot.Prediction, now.AddMinutes(1), out _));
    }

    [Fact]
    public void SkipOrNewAnchorRevokesPendingContinuationAndRetriesAreBounded()
    {
        var inbox = new RuntimeRoutePredictionInbox(); var now = DateTimeOffset.UtcNow; var anchor = At("Anchor", "a");
        var first = new BridgeRoutePrediction(anchor, [], true, "node_limit") { Cursor = "cursor" };
        inbox.ObserveAnchor(anchor, now); Assert.True(inbox.Offer(first));
        Assert.True(inbox.TryContinue(first, now, out var request));
        Assert.True(inbox.TryContinue(first, now.AddSeconds(2), out var retry)); Assert.Equal(request, retry);
        Assert.True(inbox.TryContinue(first, now.AddSeconds(4), out _));
        Assert.False(inbox.TryContinue(first, now.AddSeconds(6), out _));
        inbox.CancelContinuation();
        Assert.False(inbox.Offer(first with { Page = 1, RequestId = request.Id }));
        inbox.ObserveAnchor(At("New anchor", "b"), now);
        Assert.False(inbox.Offer(first));
    }
}
