using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class NativeLanguageSwitchRuntimeTests
{
    [Fact]
    public void MenuNarrationStaysWithOwnChoicesButNotWithNextMenu()
    {
        static TranslationRuntime.RuntimeResolvedProgressEntry Row(int seq, string kind, string node) =>
            new(new(kind, "Text", "", "game/story.rpy:" + node), null, seq);
        var previous = Row(1, "dialogue", "9#say");
        var prompt = Row(2, "dialogue", "10#menu:narration");
        var yes = Row(3, "menu", "10#menu:1");
        var no = Row(4, "menu", "10#menu:2");
        var other = Row(5, "menu", "11#menu:1");
        Assert.Equal(new[] { prompt, yes, no },
            TranslationRuntime.SelectCurrentScreenProgress([previous, prompt, yes, no]));
        Assert.Equal(new[] { other },
            TranslationRuntime.SelectCurrentScreenProgress([prompt, other]));
    }

    [Fact]
    public async Task HeldChoiceRecoversQuestionEvenWhenCaptionsArriveFirst()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        const string layer = "live_translator_schinese_from_auto";
        await fixture.State(layer, 1);
        await fixture.WaitState(1);
        await fixture.Send(new { type="playback_state", version=1, skipping=true,
            waiting_input=true, waiting_choice=true, language_session_id="native-session", language_revision=1 });
        await fixture.Menu("Open", 1);
        await fixture.Menu("Return", 1);
        await fixture.WaitCached("Open");
        await fixture.WaitCached("Return");
        const string location = "game/story.rpy:1#menu:narration";
        var context = RenPyNativeLanguageContext.Scope(layer, "renpy:" + location);
        for (var i = 0; i < 2; i++)
            await fixture.Send(new { type="capture", id="prompt" + i, kind="dialogue", text="Open the door?",
                context, node_id=location, branch_path="current", language_session_id="native-session", language_revision=1 });
        await Until(() => fixture.Cache.TryGet("auto", "zh-CN", "dialogue", context, "Open the door?", out _));
        Assert.Single(fixture.Provider.Starts.Where(text => text == "Open the door?"));
    }

    [Fact]
    public async Task HeldCtrlTranslatesBothVisibleChoicesWithoutRollbackOrKeyUp()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("live_translator_schinese_from_auto", 1);
        await fixture.WaitState(1);
        Task Skip(bool waiting) => fixture.Send(new { type="playback_state", version=1, skipping=true,
            waiting_input=waiting, waiting_choice=waiting, language_session_id="native-session", language_revision=1 });
        await Skip(false);
        await fixture.Capture("Intermediate line", 1);
        await Task.Delay(650);
        Assert.Empty(fixture.Provider.Starts);
        await Skip(true);
        await Task.Delay(120);
        await fixture.Menu("Male perspective", 1);
        await fixture.Menu("Female perspective", 1);
        await fixture.WaitCached("Male perspective");
        await fixture.WaitCached("Female perspective");
        Assert.Equal(new[] { "Female perspective", "Male perspective" }, fixture.Provider.Starts.Order().ToArray());
    }

    [Fact]
    public void HeldChoiceAllowsOnlyLiveAndResumingSkipRetiresChoice()
    {
        var state = new RuntimePlaybackState();
        var gate = new RuntimePlaybackBufferGate();
        var now = DateTimeOffset.UtcNow;
        state.Observe(new(true,"test"), now);
        var revision = state.Snapshot.StartedRevision;
        state.Observe(new(true,"test",true), now.AddSeconds(1));
        gate.ObserveState(state.Snapshot);
        Assert.False(gate.BlocksLive(now.AddSeconds(2)));
        Assert.False(gate.CanPrefetch(now.AddSeconds(2)));
        Assert.Equal(revision,state.Snapshot.StartedRevision);
        state.Observe(new(true,"test"), now.AddSeconds(3));
        gate.ObserveState(state.Snapshot);
        Assert.True(gate.BlocksLive(now.AddSeconds(4)));
        Assert.Equal(revision+1,state.Snapshot.StartedRevision);
    }

    [Theory]
    [InlineData("")]
    [InlineData("english")]
    [InlineData("russian")]
    [InlineData("japanese")]
    [InlineData("chinese")]
    public async Task ActualRuntimeKeepsTranslatorLanguagesAndTranslatesCurrentThenActualNativeSuffix(string language)
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State(language, 1);
        await fixture.Capture("Current native line", 1);
        await fixture.Prediction("Current native line", 1, ["Next native line", "Following native line"]);
        await fixture.WaitCached("Following native line");
        Assert.False(fixture.Runtime.NativeLanguagePaused);
        Assert.Equal(["Current native line", "Next native line", "Following native line"], fixture.Provider.Starts);
        Assert.All(fixture.Provider.Settings, pair => Assert.Equal(("auto", "zh-CN"), pair));
        fixture.SaveTrace("native-" + (language.Length == 0 ? "default" : language));
    }

    [Fact]
    public async Task SwitchingNativeLanguageCancelsOldCallbacksAndDoesNotResumeTheOldCatalog()
    {
        await using var fixture = new Fixture("Старая строка",
            [new("dialogue", "Старая строка", "", "game/story.rpy", "game/story.rpy:1"),
             new("dialogue", "Unrelated old catalog suffix", "", "game/story.rpy", "game/story.rpy:2")]);
        await fixture.Start();
        await fixture.State("", 1);
        await fixture.Capture("Старая строка", 1);
        await fixture.Provider.WaitStarted("Старая строка");
        await fixture.State("english", 2);
        await fixture.Provider.WaitCancelled("Старая строка");
        await fixture.Capture("The new English current", 2);
        await fixture.Prediction("The new English current", 2, ["The new English next", "The new English following"]);
        await fixture.WaitCached("The new English following");
        Assert.False(fixture.Cached("Старая строка", language: ""));
        Assert.DoesNotContain("Unrelated old catalog suffix", fixture.Provider.Starts);
        Assert.Equal(["The new English current", "The new English next", "The new English following"], fixture.Provider.Starts.Skip(1));
        Assert.All(fixture.Provider.Settings, pair => Assert.Equal(("auto", "zh-CN"), pair));
        Assert.DoesNotContain("Старая строка", fixture.Provider.Items.Last().GameContext!.Previous);
        fixture.SaveTrace("inflight-switch-cancel-and-actual-suffix");
    }

    [Fact]
    public async Task DurableProgressFallbackRejectsOldLanguageOldProcessAndLegacyInventory()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.WaitState(1);
        await fixture.State("english", 2);
        await fixture.WaitState(2);
        fixture.AppendProgress("Old revision", "native-session", 1);
        fixture.AppendProgress("Old bridge process", "retired-session", 2);
        fixture.AppendProgress("Legacy historical row", "", 0);
        fixture.AppendProgress("Current durable English", "native-session", 2);
        await fixture.WaitCached("Current durable English");
        Assert.Equal(["Current durable English"], fixture.Provider.Starts);
        fixture.SaveTrace("durable-language-epoch-fallback");
    }

    [Fact]
    public async Task FileWrittenBeforeTheSocketStateArrivesIsRetainedUntilItsEpochIsValidated()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.WaitState(1);
        fixture.AppendProgress("Future durable current", "native-session", 2, language: "english");
        await fixture.WaitEvent("native_progress_deferred");
        Assert.Empty(fixture.Provider.Starts);
        await fixture.State("english", 2);
        await fixture.WaitCached("Future durable current");
        Assert.Equal(["Future durable current"], fixture.Provider.Starts);
        fixture.SaveTrace("file-ahead-of-socket-state");
    }

    [Fact]
    public async Task LanguageSwitchBetweenMonitorSnapshotAndDrainPreservesTheNewCurrentCapture()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.WaitState(1);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 1;
        fixture.Runtime.NativeProgressReadStarting = () => { if (Interlocked.Exchange(ref first, 0) != 0) { entered.Set(); release.Wait(); } };
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(8))));
            await fixture.State("english", 2);
            await fixture.Capture("Current capture across the drain boundary", 2);
            await fixture.WaitCaptured("Current capture across the drain boundary", 1);
            release.Set();
            await fixture.WaitCached("Current capture across the drain boundary");
            Assert.Equal(["Current capture across the drain boundary"], fixture.Provider.Starts);
            fixture.SaveTrace("language-monitor-drain-handoff");
        }
        finally { release.Set(); fixture.Runtime.NativeProgressReadStarting = null; }
    }

    [Theory]
    [InlineData("", "auto")]
    [InlineData("english", "en")]
    public async Task OfflineCatalogueAndLiveCaptureReuseTheSameProvenSourceLayer(string layer, string source)
    {
        await using var fixture = new Fixture(source: source);
        await fixture.Start();
        await fixture.OfflineCatalogue(layer, "The pretranslated source line");
        Assert.Single(fixture.Provider.Starts);
        await fixture.State(layer, 1);
        await fixture.Capture("The pretranslated source line", 1);
        await fixture.WaitResolved("The pretranslated source line", 1);
        await fixture.WaitCached("The pretranslated source line");
        Assert.Single(fixture.Provider.Starts);
        Assert.Equal((source, "zh-CN"), Assert.Single(fixture.Provider.Settings));
        fixture.SaveTrace("offline-live-reuse-" + (layer.Length == 0 ? "default" : layer));
    }

    [Fact]
    public void DeferredFileEpochsAreBoundedExpireAndRequireTheExactSession()
    {
        var inbox = new TranslationRuntime.RuntimeNativeLanguageProgressInbox();
        var now = DateTimeOffset.UtcNow;
        var future = Enumerable.Range(1, 200).Select(i => new TranslationRuntime.RuntimeProgressEntry("dialogue", "future " + i,
            RenPyNativeLanguageContext.Scope("", ""), "game/story.rpy:1", LanguageSessionId: "session", LanguageRevision: 2)).ToArray();
        Assert.Empty(inbox.Drain(future, null, now));
        Assert.Empty(inbox.Drain([], new(true, "", "zh-CN", "", 2, "other-session", 2), now));
        Assert.Equal(128, inbox.Drain([], new(true, "", "zh-CN", "", 2, "session", 2), now).Count);
        Assert.Empty(inbox.Drain([], new(true, "", "zh-CN", "", 2, "session", 2), now));
        Assert.Empty(inbox.Drain(future, null, now));
        Assert.Empty(inbox.Drain([], null, now.AddSeconds(11)));
        Assert.Empty(inbox.Drain([], new(true, "", "zh-CN", "", 2, "session", 2), now.AddSeconds(11)));
        Assert.Empty(inbox.Drain(future, null, now));
        Assert.Empty(inbox.Drain([], new(true, "", "zh-CN", "", 2, "session", 2), now.AddSeconds(11)));
    }

    [Fact]
    public async Task StaleSocketMessagesAndTargetMismatchCannotChangeTheSessionOrQueueOldText()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.State("english", 2);
        await fixture.State("russian", 1);
        await fixture.State("japanese", 3, target: "ja");
        await fixture.Capture("Stale socket row", 1);
        await fixture.Capture("Wrong process row", 2, session: "retired-session");
        await fixture.LegacyCapture("Missing epoch row");
        await fixture.Capture("Accepted current row", 2);
        await fixture.WaitCached("Accepted current row");
        Assert.Equal([1L, 2L], fixture.States.Select(state => state.LanguageRevision));
        Assert.Equal(["Accepted current row"], fixture.Provider.Starts);
        Assert.False(fixture.Runtime.NativeLanguagePaused);
        fixture.SaveTrace("stale-socket-target-safety");
    }

    [Fact]
    public async Task LegacyPausedBridgeRequiresUpdateAndV2RestoresCaptureWithoutChangingNativeSelection()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.Send(new { type = "native_language_state", version = 1, active = false, language = "english", expected_language = "zh-CN" });
        await Until(() => fixture.Status.Contains("游戏文字桥需要更新。请保存进度后正常退出游戏，再开始翻译。"));
        Assert.True(fixture.Runtime.NativeLanguagePaused);
        Assert.Contains("游戏文字桥需要更新。请保存进度后正常退出游戏，再开始翻译。", fixture.Status);
        await fixture.LegacyCapture("Legacy must not fake recovery");
        await fixture.State("english", 1);
        await fixture.Capture("Recovered English", 1);
        await fixture.WaitCached("Recovered English");
        Assert.Equal(["Recovered English"], fixture.Provider.Starts);
        Assert.False(fixture.Runtime.NativeLanguagePaused);
    }

    [Fact]
    public async Task NoLanguageMetadataRetainsLegacyEngineCapture()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.LegacyCapture("Ordinary legacy source");
        await fixture.WaitCached("Ordinary legacy source");
        Assert.Equal(["Ordinary legacy source"], fixture.Provider.Starts);
    }

    [Theory]
    [InlineData("russian", "Привет мир", "zh-CN")]
    [InlineData("japanese", "今日はここにいます", "zh-CN")]
    [InlineData("chinese", "今天我们在这里", "en")]
    public async Task NativeScriptDoesNotOverrideAutomaticSourceOrTheConfiguredTarget(string language, string text, string target)
    {
        await using var fixture = new Fixture(target: target);
        await fixture.Start();
        await fixture.State(language, 1, target);
        await fixture.Capture(text, 1);
        await fixture.WaitCached(text);
        Assert.Equal(("auto", target), Assert.Single(fixture.Provider.Settings));
        Assert.False(fixture.Runtime.NativeLanguagePaused);
        fixture.SaveTrace("script-" + language + "-to-" + target);
    }

    [Theory]
    [InlineData("japanese", "無料", "zh-CN", "ja")]
    [InlineData("jpn", "無料", "zh-CN", "ja")]
    [InlineData("ja_jp", "無料", "zh-CN", "ja")]
    [InlineData("live_translator_japanese", "無料", "zh-CN", "ja")]
    [InlineData("live_translator_japanese_from_auto", "無料", "zh-CN", "ja")]
    [InlineData("tchinese", "這個房間很漂亮", "zh-CN", "zh-TW")]
    [InlineData("live_translator_tchinese_from_russian", "這個房間很漂亮", "zh-CN", "zh-TW")]
    [InlineData("schinese", "这个房间很漂亮", "zh-TW", "zh-CN")]
    public async Task PureHanJapaneseAndDifferentChineseVariantsAreNotMistakenForFinishedTarget(string language, string text, string target, string hint)
    {
        await using var fixture = new Fixture(target: target);
        await fixture.Start();
        await fixture.State(language, 1, target);
        await fixture.Capture(text, 1);
        await fixture.WaitCached(text);
        Assert.Equal(hint, Assert.Single(fixture.Provider.Items).NativeSourceLanguageHint);
        Assert.Equal(("auto", target), Assert.Single(fixture.Provider.Settings));
        var plan = OfflineTextPlan.Create(fixture.Provider.Items.ToArray(), sourceLanguage: "auto", targetLanguage: target);
        Assert.Equal(text, Assert.Single(plan.Texts));
        fixture.SaveTrace("native-han-boundary-" + language + "-to-" + target);
    }

    [Fact]
    public async Task NativeSimplifiedChineseAlreadyAtTargetDoesNotRequestTheProvider()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("schinese", 1);
        await fixture.Capture("这个房间很漂亮", 1);
        await fixture.WaitEvent("native_text_bypass");
        Assert.Empty(fixture.Provider.Starts);
        Assert.False(fixture.Runtime.NativeLanguagePaused);
    }

    [Theory]
    [InlineData("live_translator_tchinese", "zh-TW")]
    [InlineData("live_translator_schinese_from_japanese", "zh-CN")]
    [InlineData("live_translator_japanese_from_schinese", "ja")]
    [InlineData("zh_hk", "zh-TW")]
    [InlineData("traditional_chinese", "zh-TW")]
    [InlineData("live_translator_unknown_from_japanese", "")]
    [InlineData("live_translator_japanese_from_", "")]
    [InlineData("live_translator_japanese_from_unsafe/path", "")]
    [InlineData("live_translator_japanese\n", "")]
    public void NativeLanguageHintsUseTheManagedTargetTokenAndRejectUnsafeOrUnknownNames(string name, string hint)
        => Assert.Equal(hint, NativeTextPolicy.NativeLanguageHint(name, "configured_target", "zh-CN"));

    [Theory]
    [InlineData("cn", "zh-CN", true)]
    [InlineData("schinese", "zh-CN", true)]
    [InlineData("tchinese", "zh-CN", false)]
    [InlineData("cn", "zh-TW", false)]
    [InlineData("forged_target", "zh-CN", false)]
    public async Task BundledNativeTargetRequiresInventoryEvidenceAndTheConfiguredVariant(string nativeTarget, string target, bool accepted)
    {
        await using var fixture = new Fixture(target: target);
        fixture.LanguageEvidence(nativeTarget);
        await fixture.Start();
        await fixture.State("english", 1, nativeTarget);
        if (!accepted) await fixture.State("english", 1, target);
        await fixture.WaitState(1);
        Assert.Equal(accepted ? nativeTarget : target, Assert.Single(fixture.States).ExpectedLanguage);
        await fixture.Capture("A current untranslated native line", 1);
        await fixture.WaitCached("A current untranslated native line");
        Assert.Equal(("auto", target), Assert.Single(fixture.Provider.Settings));
    }

    [Fact]
    public async Task BlockingCatalogCancellationCannotLetAnOldProviderCallbackPublishOrBlockNewCapture()
    {
        await using var fixture = new Fixture("Old blocked callback");
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.WaitState(1);
        using var producer = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var registration = producer.Token.Register(() => { entered.Set(); release.Wait(); });
        fixture.CatalogCancellation(producer);
        try
        {
            await fixture.Capture("Old blocked callback", 1);
            await fixture.Provider.WaitStarted("Old blocked callback");
            await fixture.State("english", 2);
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(8))));
            Assert.True(producer.IsCancellationRequested);
            fixture.Provider.PublishLate("Old blocked callback");
            await fixture.Provider.WaitCancelled("Old blocked callback");
            Assert.False(fixture.Cached("Old blocked callback", language: "russian"));
            await fixture.Capture("Current despite blocked external cancel", 2);
            await fixture.WaitCached("Current despite blocked external cancel");
            Assert.False(release.IsSet);
            fixture.SaveTrace("blocked-catalog-cancel-publication-guard");
        }
        finally { release.Set(); fixture.CatalogCancellation(null); }
    }

    [Fact]
    public async Task BlockingProviderCancellationDoesNotBlockTheBridgeReaderOrPublishOldResults()
    {
        await using var fixture = new Fixture("Old provider callback", blockProviderCancellation: true);
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.Capture("Old provider callback", 1);
        await fixture.Provider.WaitStarted("Old provider callback");
        await fixture.State("english", 2);
        Assert.True(await Task.Run(() => fixture.Provider.CancelEntered.Wait(TimeSpan.FromSeconds(8))));
        await fixture.WaitState(2);
        fixture.Provider.PublishLate("Old provider callback");
        Assert.False(fixture.Cached("Old provider callback", language: "russian"));
        await fixture.Capture("Current captured while cancellation is blocked", 2);
        await fixture.WaitCaptured("Current captured while cancellation is blocked", 1);
        Assert.False(fixture.Provider.CancelRelease.IsSet);
        fixture.Provider.CancelRelease.Set();
        await fixture.WaitCached("Current captured while cancellation is blocked");
        Assert.False(fixture.Cached("Old provider callback", language: "russian"));
        fixture.SaveTrace("blocked-provider-cancel-reader");
    }

    [Fact]
    public async Task EnglishGermanEnglishHomographUsesSeparateStableLayersAndReusesOnlyTheReturningLayer()
    {
        await using var fixture = new Fixture();
        fixture.Cache.Set("auto", "zh-CN", "menu", "", "Gift", "无来源层旧译文");
        await fixture.Start();
        await fixture.State("english", 1);
        await fixture.Menu("Gift", 1);
        await fixture.WaitCached("Gift");
        Assert.True(fixture.Cache.TryGet("auto", "zh-CN", "menu", RenPyNativeLanguageContext.Scope("english", "same-menu"), "Gift", out var english));
        Assert.Equal("礼物", english);
        await fixture.State("german", 2);
        await fixture.Menu("Gift", 2);
        await fixture.WaitCached("Gift");
        Assert.True(fixture.Cache.TryGet("auto", "zh-CN", "menu", RenPyNativeLanguageContext.Scope("german", "same-menu"), "Gift", out var german));
        Assert.Equal("毒药", german);
        await fixture.State("english", 3);
        await fixture.Menu("Gift", 3);
        await fixture.WaitCaptured("Gift", 3);
        await fixture.WaitResolved("Gift", 3);
        Assert.Equal(["Gift", "Gift"], fixture.Provider.Starts);
        Assert.Equal(["english", "german"], fixture.Provider.Items.Select(item => item.GameContext!.NativeLanguage));
        Assert.All(fixture.Provider.Settings, pair => Assert.Equal(("auto", "zh-CN"), pair));
        Assert.True(fixture.Cache.TryGet("auto", "zh-CN", "menu", "", "Gift", out var preserved));
        Assert.Equal("无来源层旧译文", preserved);
        fixture.SaveTrace("homograph-english-german-return");
    }

    [Fact]
    public void NameGlossaryKeepsTheLayerAndSharedEnglishUiDoesNotCrossNativeLayers()
    {
        var first = TranslationCache.IdentityContext("name", RenPyNativeLanguageContext.Scope("english", "scene-a"));
        Assert.Equal(first, TranslationCache.IdentityContext("name", RenPyNativeLanguageContext.Scope("english", "scene-b")));
        Assert.NotEqual(first, TranslationCache.IdentityContext("name", RenPyNativeLanguageContext.Scope("german", "scene-a")));
        var root = Path.Combine(Path.GetTempPath(), "native-scope-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cache = new TranslationCache(Path.Combine(root, "cache.json"));
            cache.InstallSharedUi("auto", "zh-CN");
            Assert.True(cache.TryGet("auto", "zh-CN", "ui", RenPyNativeLanguageContext.Scope("english", "menu:save"), "Save", out _));
            Assert.False(cache.TryGet("auto", "zh-CN", "ui", RenPyNativeLanguageContext.Scope("german", "menu:save"), "Save", out _));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FirstV2EpochAlsoRevokesOfflineBackgroundLateResults()
    {
        await using var fixture = new Fixture("Old offline work");
        await fixture.Start();
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        var old = fixture.Coordinator.RequestWithState("dialogue", "Old offline work");
        await fixture.Provider.WaitStarted("Old offline work");
        await fixture.State("english", 1);
        await fixture.Provider.WaitCancelled("Old offline work");
        Assert.Null(await old.Completion);
        await fixture.Capture("Foreground after switch", 1);
        await fixture.WaitCached("Foreground after switch");
        Assert.False(fixture.Cached("Old offline work", legacy: true));
        fixture.SaveTrace("offline-background-switch-late-result");
    }

    [Fact]
    public async Task SocketLookupReturnsCurrentEpochAndDoesNotSendAnOldLanguageCompletion()
    {
        await using var fixture = new Fixture("Old socket request");
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.Lookup("Old socket request", "old-request", 1);
        await fixture.Provider.WaitStarted("Old socket request");
        await fixture.State("english", 2);
        await fixture.Provider.WaitCancelled("Old socket request");
        await fixture.Lookup("New socket request", "current-request", 2);
        var replies = await fixture.ReadUntilTranslation("current-request");
        Assert.DoesNotContain(replies, reply => reply.GetProperty("type").GetString() is "translation" or "translation_failed"
            && reply.GetProperty("id").GetString() == "old-request");
        var current = replies.Last();
        Assert.Equal("native-session", current.GetProperty("language_session_id").GetString());
        Assert.Equal(2, current.GetProperty("language_revision").GetInt64());
        Assert.False(fixture.Cached("Old socket request", language: "russian"));
        fixture.SaveTrace("socket-reply-epoch");
    }

    [Fact]
    public async Task RetiredConnectionAndForgedCurrentLayerCannotQueueLookupWork()
    {
        await using var fixture = new Fixture();
        await fixture.Start();
        await fixture.State("russian", 1);
        await fixture.WaitState(1);
        var retired = await fixture.ReplaceConnection();
        await fixture.State("english", 2);
        await fixture.WaitState(2);
        await retired.WriteLineAsync(JsonSerializer.Serialize(new { type = "lookup", id = "retired-lookup", kind = "dialogue",
            text = "Retired socket must not submit", context = RenPyNativeLanguageContext.Scope("russian", ""),
            language_session_id = "native-session", language_revision = 1 }));
        await fixture.Send(new { type = "lookup", id = "wrong-layer", kind = "dialogue", text = "Forged old layer",
            context = RenPyNativeLanguageContext.Scope("russian", ""), language_session_id = "native-session", language_revision = 2 });
        await fixture.Lookup("Accepted active socket", "active-lookup", 2);
        await fixture.ReadUntilTranslation("active-lookup");
        Assert.Equal(["Accepted active socket"], fixture.Provider.Starts);
        fixture.SaveTrace("retired-connection-and-layer-rejection");
    }

    [Theory]
    [InlineData("v3\tunsafe/session\t1\tdialogue\tQQ==\t\teA==")]
    [InlineData("v3\tnonce\t0\tdialogue\tQQ==\t\teA==")]
    [InlineData("v3\tnonce\t9007199254740992\tdialogue\tQQ==\t\teA==")]
    public void InvalidDurableEpochIsRejected(string line) => Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(line, out _));

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "language-switch-" + Guid.NewGuid().ToString("N"));
        private readonly string _data;
        private readonly TranslationTimeline _timeline;
        private readonly BridgeServer _server;
        private TcpClient? _client;
        private StreamWriter? _writer;
        private StreamReader? _reader;
        private readonly List<(TcpClient Client, StreamWriter Writer)> _retired = [];
        private int _port, _connections;
        private readonly string _target;
        private readonly string _source;
        private readonly AppSettings _settings;
        private readonly Dictionary<long, string> _wireLanguages = new();
        private string? _currentLanguage;
        private string _currentKind = "dialogue";
        private string _currentScene = "";
        public Fixture(string blocked = "", CatalogEntry[]? entries = null, string target = "zh-CN", bool blockProviderCancellation = false, string source = "auto")
        {
            _target = target;
            _source = source;
            _data = Path.Combine(_root, "LiveTranslatorData");
            Directory.CreateDirectory(_data);
            var settings = _settings = new AppSettings { SourceLanguage = source, TargetLanguage = target, PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt2", WorkerParallelism = 1 };
            Cache = new(Path.Combine(_data, "translations.json"));
            Provider = new(blocked, blockProviderCancellation);
            _timeline = new(Path.Combine(_data, "timeline.jsonl"), maximumEntries: 10000);
            Coordinator = new(Cache, Provider, settings, minimumRequestInterval: TimeSpan.Zero, timeline: _timeline);
            _server = new(Coordinator, timeline: _timeline);
            var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(_root, "never-launched.exe"), _root, Path.Combine(_root, "game"), "isolated");
            Runtime = (TranslationRuntime)typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke([Coordinator, _server, _timeline, TextWriter.Null, Path.Combine(_data, "debug.log"), _data, game, Cache, settings]);
            entries ??= [];
            typeof(TranslationRuntime).GetField("_catalogEntries", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, entries);
            typeof(TranslationRuntime).GetField("_catalogSourceBatchIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, new CatalogSourceBatchIndex(entries));
            _server.ValidateBridgeProcess = _ => true;
            _server.NativeLanguageStateObserved += state => States.Enqueue(state);
            _server.ConnectionStateObserved += state => { if (state.Connected) Interlocked.Increment(ref _connections); };
            Runtime.StatusChanged += text => Status.Enqueue(text);
        }
        public TranslationRuntime Runtime { get; }
        public TranslationCoordinator Coordinator { get; }
        public TranslationCache Cache { get; }
        public ControlledProvider Provider { get; }
        public ConcurrentQueue<BridgeNativeLanguageState> States { get; } = new();
        public ConcurrentQueue<string> Status { get; } = new();
        public void LanguageEvidence(string name) => typeof(TranslationRuntime).GetField("_launchLanguagePlan", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Runtime, new RenPyLaunchLanguagePlan(null, null, null, [new(name, 1, 0, 1, false)]));
        public void CatalogCancellation(CancellationTokenSource? source) => typeof(TranslationRuntime).GetField("_catalogRunCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, source);
        public async Task OfflineCatalogue(string language, string text)
        {
            var gameDirectory = Path.Combine(_root, "game");
            Directory.CreateDirectory(gameDirectory);
            RenPySourceLanguageLayer? layer = null;
            if (language.Length > 0)
            {
                Directory.CreateDirectory(Path.Combine(gameDirectory, "tl", language));
                await File.WriteAllTextAsync(Path.Combine(gameDirectory, "tl", language, "strings.rpy"),
                    "translate " + language + " strings:\n    old \"Original\"\n    new \"" + text + "\"\n");
                layer = RenPySourceLanguageLayer.Load(gameDirectory, _source);
                Assert.NotNull(layer);
            }
            typeof(TranslationRuntime).GetField("_launchLanguagePlan", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Runtime, new RenPyLaunchLanguagePlan(layer, layer?.LanguageName, null, []));
            typeof(TranslationRuntime).GetMethod("ConfigureCatalogNativeLanguageScope", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Runtime, []);
            Coordinator.SetProjectPretranslationEnabled(true);
            await TranslationRuntime.PretranslateProjectAsync([new("dialogue", text, "", "game/story.rpy", "game/story.rpy:1")],
                Coordinator, Cache, _settings, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
            Coordinator.SetProjectPretranslationEnabled(false);
        }
        public async Task Start()
        {
            _port = _server.Start();
            _client = new("127.0.0.1", _port);
            _writer = new(_client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            _reader = new(_client.GetStream(), Encoding.UTF8, leaveOpen: true);
            await Send(new { type = "bridge_hello", pid = Environment.ProcessId });
            await _server.FirstReady.WaitAsync(TimeSpan.FromSeconds(5));
            Coordinator.SuspendColdBackground();
            var cancellation = (CancellationTokenSource)typeof(TranslationRuntime).GetField("_runtimeMissMonitorCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime)!;
            typeof(TranslationRuntime).GetField("_runtimeMissMonitorTask", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime,
                typeof(TranslationRuntime).GetMethod("MonitorRuntimeMissesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Runtime, [cancellation.Token]));
        }
        public async Task<StreamWriter> ReplaceConnection()
        {
            var previous = _writer!;
            _retired.Add((_client!, previous));
            _reader?.Dispose();
            var expected = Volatile.Read(ref _connections) + 1;
            _client = new("127.0.0.1", _port);
            _writer = new(_client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            _reader = new(_client.GetStream(), Encoding.UTF8, leaveOpen: true);
            await Send(new { type = "bridge_hello", pid = Environment.ProcessId });
            await Until(() => Volatile.Read(ref _connections) >= expected);
            return previous;
        }
        public Task Send(object message) => _writer!.WriteLineAsync(JsonSerializer.Serialize(message));
        public Task State(string language, long revision, string target = "zh-CN")
        {
            _wireLanguages[revision] = language;
            return Send(new { type = "native_language_state", version = 2, active = true,
                language, expected_language = target, language_session_id = "native-session", language_revision = revision });
        }
        public Task Capture(string text, long revision, string session = "native-session")
        {
            _currentLanguage = _wireLanguages[revision];
            _currentKind = "dialogue"; _currentScene = "";
            return Send(new { type = "capture", id = "anchor-" + revision,
                kind = "dialogue", text, context = RenPyNativeLanguageContext.Scope(_currentLanguage, ""), node_id = "game/story.rpy:1", branch_path = "game/story.rpy", route_anchor = true,
                language_session_id = session, language_revision = revision });
        }
        public Task LegacyCapture(string text) => Send(new { type = "capture", id = "legacy", kind = "dialogue", text, context = "", node_id = "game/story.rpy:1" });
        public Task Menu(string text, long revision)
        {
            _currentLanguage = _wireLanguages[revision]; _currentKind = "menu"; _currentScene = "same-menu";
            return Send(new { type = "capture", id = "menu-" + revision, kind = "menu", text,
                context = RenPyNativeLanguageContext.Scope(_currentLanguage, _currentScene), node_id = "game/story.rpy:1#menu:0",
                language_session_id = "native-session", language_revision = revision });
        }
        public Task Lookup(string text, string id, long revision) => Send(new { type = "lookup", id, kind = "dialogue", text, context = RenPyNativeLanguageContext.Scope(_wireLanguages[revision], ""),
            language_session_id = "native-session", language_revision = revision });
        public async Task<JsonElement[]> ReadUntilTranslation(string id)
        {
            var replies = new List<JsonElement>();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (true)
            {
                using var document = JsonDocument.Parse((await _reader!.ReadLineAsync(limit.Token))!);
                var reply = document.RootElement.Clone(); replies.Add(reply);
                if (reply.GetProperty("type").GetString() == "translation" && reply.GetProperty("id").GetString() == id) return replies.ToArray();
            }
        }
        public Task Prediction(string anchorText, long revision, string[] texts) => Send(new { type = "prediction", version = 1,
            anchorId = "anchor-" + revision, anchorKind = "dialogue", anchorText, anchorContext = RenPyNativeLanguageContext.Scope(_wireLanguages[revision], ""), anchorLocation = "game/story.rpy:1",
            entries = texts.Select((text, index) => new { kind = "dialogue", text, context = RenPyNativeLanguageContext.Scope(_wireLanguages[revision], ""), node_id = "game/story.rpy:" + (index + 2), branch_path = "game/story.rpy", confidence = "static" }),
            language_session_id = "native-session", language_revision = revision });
        public void AppendProgress(string text, string session, long revision, string? language = null)
        {
            var line = session.Length == 0 ? "v1\tdialogue\t" : "v3\t" + session + "\t" + revision + "\tdialogue\t";
            var context = session.Length == 0 ? "" : RenPyNativeLanguageContext.Scope(language ?? _wireLanguages[revision], "");
            if (session == "native-session" && (language ?? _wireLanguages[revision]) == _wireLanguages.GetValueOrDefault(States.LastOrDefault()?.LanguageRevision ?? 0)) _currentLanguage = language ?? _wireLanguages[revision];
            File.AppendAllText(Path.Combine(_data, "runtime-progress.tsv"), line + Encode(text) + "\t" + Encode(context) + "\t" + Encode("game/story.rpy:1") + "\n");
            ((RuntimeProgressSignal)typeof(TranslationRuntime).GetField("_progressSignal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime)!).Notify();
        }
        public bool Cached(string text, string? language = null, bool legacy = false)
        {
            var layer = language ?? _currentLanguage ?? States.LastOrDefault(state => state.Version == 2)?.Language;
            return Cache.TryGet(_source, _target, _currentKind, legacy || layer is null ? "" : RenPyNativeLanguageContext.Scope(layer, _currentScene), text, out _);
        }
        public Task WaitCached(string text) => Until(() => Cached(text));
        public Task WaitState(long revision) => Until(() => States.Any(state => state.Version == 2 && state.LanguageRevision == revision));
        public Task WaitEvent(string name) => Until(() =>
        {
            _timeline.Flush(); using var file = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file); return reader.ReadToEnd().Contains("\"event\":\"" + name + "\"", StringComparison.Ordinal);
        });
        private string[] Timeline()
        { _timeline.Flush(); using var file = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var reader = new StreamReader(file); return reader.ReadToEnd().Split('\n'); }
        public Task WaitCaptured(string text, int count) => Until(() => Timeline().Count(line => line.Contains("\"event\":\"capture\"", StringComparison.Ordinal) && line.Contains(text, StringComparison.Ordinal)) >= count);
        public Task WaitResolved(string text, int count) => Until(() => Timeline().Count(line => line.Contains("\"event\":\"progress_resolved\"", StringComparison.Ordinal) && line.Contains(text, StringComparison.Ordinal)) >= count);
        public void SaveTrace(string name)
        {
            var destination = Environment.GetEnvironmentVariable("EN_CN_LT_TEST_TRACE_DIRECTORY");
            if (string.IsNullOrEmpty(destination)) return;
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "language-" + name + ".json"), JsonSerializer.Serialize(new { starts = Provider.Starts, settings = Provider.Settings.ToArray(), states = States.ToArray(), trace = Provider.Trace.ToArray() }, new JsonSerializerOptions { WriteIndented = true }));
            _timeline.Flush(); File.Copy(_timeline.Path, Path.Combine(destination, "language-" + name + ".timeline.jsonl"), true);
        }
        public async ValueTask DisposeAsync()
        {
            foreach (var retired in _retired) { retired.Client.Dispose(); retired.Writer.Dispose(); }
            Provider.CancelRelease.Set(); _client?.Dispose(); await Runtime.DisposeAsync(); _writer?.Dispose(); _reader?.Dispose(); Directory.Delete(_root, true);
        }
    }
    private sealed class ControlledProvider(string blocked, bool blockProviderCancellation) : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _cancelled = new();
        private readonly ConcurrentQueue<string> _starts = new();
        private readonly ConcurrentDictionary<string, Action> _lateCallbacks = new();
        public ConcurrentQueue<object> Trace { get; } = new();
        public ConcurrentQueue<(string Source, string Target)> Settings { get; } = new();
        public ConcurrentQueue<TranslationRequestItem> Items { get; } = new();
        public string[] Starts => _starts.ToArray();
        public string DisplayName => "Controlled language memory provider";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1000000;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task WaitStarted(string text) => _started.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(8));
        public Task WaitCancelled(string text) => _cancelled.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(8));
        public void PublishLate(string text) => _lateCallbacks[text]();
        public ManualResetEventSlim CancelEntered { get; } = new();
        public ManualResetEventSlim CancelRelease { get; } = new();
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) => TranslateStreamingAsync(items, settings, progress, null, cancellationToken);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted, CancellationToken cancellationToken)
        {
            foreach (var item in items) { _starts.Enqueue(item.Text); Items.Enqueue(item); Settings.Enqueue((settings.SourceLanguage, settings.TargetLanguage));
                _lateCallbacks[item.Text] = () => itemCompleted?.Invoke(new(item.Id, "过时迟到译文 " + item.Text));
                Trace.Enqueue(new { phase = "submitted", item.Text, item.GameContext }); _started.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(); }
            try
            {
                if (items.Any(item => item.Text == blocked))
                {
                    var wait = Task.Delay(Timeout.Infinite, cancellationToken);
                    using var registration = blockProviderCancellation ? cancellationToken.Register(() => { CancelEntered.Set(); CancelRelease.Wait(); }) : default;
                    await wait;
                }
                foreach (var item in items) { itemCompleted?.Invoke(new(item.Id, item.Text == "Gift"
                    ? item.GameContext?.NativeLanguage == "german" ? "毒药" : "礼物"
                    : settings.TargetLanguage == "en" ? "A translated English sentence." : "正确译文 " + item.Text)); Trace.Enqueue(new { phase = "completed", item.Text }); }
                return new Dictionary<string, string>();
            }
            catch (OperationCanceledException)
            {
                foreach (var item in items) { itemCompleted?.Invoke(new(item.Id, "旧代次迟到译文 " + item.Text)); Trace.Enqueue(new { phase = "cancelled", item.Text });
                    _cancelled.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(); }
                throw;
            }
        }
    }
    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static async Task Until(Func<bool> predicate)
    { using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8)); while (!predicate()) await Task.Delay(10, limit.Token); }
}
