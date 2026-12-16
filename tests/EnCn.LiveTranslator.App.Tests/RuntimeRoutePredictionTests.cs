using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RuntimeRoutePredictionTests
{
    private const string MissingDialogue = "It could be. But if you mention this to the Queen please don't tell her what transpired there with [w2]. Because then she might be curious of other things.";

    [Theory]
    [InlineData(MissingDialogue)]
    [InlineData("I spoke to [w2] 2 times.")]
    public async Task CurrentDialogueKeepsExactSourceAndDoesNotAcceptAnOldNumericTemplate(string source)
    {
        await using var fixture = new RuntimeFixture();
        var oldTemplate = source.Replace("[w2]", "[w{0}]").Replace(" 2 times", " {1} times");
        fixture.SeedCache(oldTemplate, "renpy:scene:1#say");
        var candidates = new Dictionary<string, TranslationRuntime.RuntimeMissCandidate>();
        var completed = new HashSet<string>();
        long sequence = 0;
        fixture.Runtime.AddOrPromoteCurrentCandidate(
            new("dialogue", source, "renpy:scene:1#say", "scene:1#say"),
            "game/scene.rpy", 0, 1, candidates, completed, new HashSet<string>(), ref sequence);
        Assert.Equal(source, Assert.Single(candidates.Values).SourceText);
        Assert.Empty(completed);
    }

    [Theory]
    [InlineData(MissingDialogue)]
    [InlineData("I spoke to [w2] 2 times.")]
    public async Task RouteDialogueKeepsExactSourceAndDoesNotAcceptAnOldNumericTemplate(string source)
    {
        await using var fixture = new RuntimeFixture();
        var oldTemplate = source.Replace("[w2]", "[w{0}]").Replace(" 2 times", " {1} times");
        fixture.SeedCache(oldTemplate, "renpy:scene:1#say");
        var candidates = new Dictionary<string, TranslationRuntime.RuntimeMissCandidate>();
        var completed = new HashSet<string>();
        long sequence = 0;
        fixture.Runtime.AddRoutePredictionCandidates(new(
            Anchor("anchor", "Current", "scene:0#say"),
            [Entry(source, "scene:1#say")], false, "complete"),
            1, candidates, completed, ref sequence);
        Assert.Equal(source, Assert.Single(candidates.Values).SourceText);
        Assert.Empty(completed);
    }

    [Fact]
    public async Task RealCaptureAndLookaheadPublishTheExactVariableSourceOnce()
    {
        await using var fixture = new RuntimeFixture(local: true);
        fixture.SeedCache(MissingDialogue.Replace("[w2]", "[w{0}]"), "renpy:scene:1#say");
        fixture.StartMonitor();
        var anchor = Anchor("missing", MissingDialogue, "scene:1#say");
        fixture.Capture(anchor);
        fixture.Predict(anchor, Entry(MissingDialogue, "scene:1#say"));
        var protectedSource = RenPyTextProtector.Protect(MissingDialogue).Text;
        await fixture.Draft.WaitForAsync(protectedSource);
        await fixture.WaitForCachedAsync(MissingDialogue, "renpy:scene:1#say");
        Assert.Equal(1, fixture.Draft.CallCountFor(protectedSource));
    }

    [Fact]
    public async Task LocalWindowDrainsBeyondThirtyAndRefillsOnOneRealAdvanceWithoutRepeatingCache()
    {
        await using var fixture = new RuntimeFixture(local: true);
        fixture.StartMonitor();
        fixture.Playback(false);
        var anchor = Anchor("local-first", "Current", "game/story.rpy:1#say");
        // Letters keep each sentence distinct after the runtime's numeric-template protection.
        var entries = Enumerable.Range(1, 121).Select(i => Entry("Local future " + new string((char)('a' + i % 26), i / 26 + 1),
            "game/future.rpy:" + i + "#say")).ToArray();
        fixture.Capture(anchor);
        fixture.Predict(anchor, entries);
        try { await fixture.Draft.WaitForAsync(entries[119].Text, TimeSpan.FromSeconds(5)); }
        catch (TimeoutException error) { throw new TimeoutException(fixture.DebugSnapshot(), error); }
        Assert.False(fixture.Draft.HasSeen(entries[120].Text));
        var next = Anchor("local-second", entries[0].Text, entries[0].NodeId!);
        fixture.Capture(next);
        fixture.Predict(next, entries.Skip(1).ToArray());
        await fixture.Draft.WaitForAsync(entries[120].Text, TimeSpan.FromSeconds(5));
        Assert.All(entries, entry => Assert.Equal(1, fixture.Draft.CallCountFor(entry.Text)));
        Assert.False(fixture.Draft.HasSeen("Flat obsolete next"));
    }

    [Fact]
    public async Task LocalSkipHoldsPredictionUntilStoppedAndThenUsesLatestRoute()
    {
        await using var fixture = new RuntimeFixture(local: true);
        fixture.StartMonitor();
        fixture.Playback(true);
        var old = Anchor("skip-old", "Current", "game/story.rpy:1#say");
        fixture.Capture(old);
        fixture.Predict(old, Entry("Skipped obsolete future", "game/old.rpy:1#say"));
        var latest = Anchor("skip-latest", "Branch current", "game/branch.rpy:1#say");
        fixture.Capture(latest);
        fixture.Predict(latest, Entry("Latest local future", "game/new.rpy:2#say"));
        fixture.Playback(false);
        await fixture.Draft.WaitForAsync("Latest local future");
        Assert.False(fixture.Draft.HasSeen("Skipped obsolete future"));
    }

    [Fact]
    public async Task NativeChineseIsPreservedWhileTheFollowingEnglishGapIsTranslated()
    {
        await using var fixture = new RuntimeFixture();
        fixture.StartMonitor();
        var anchor = Anchor("native", "游戏自带中文对白。", "game/native.rpy:1#say");
        fixture.Capture(anchor);
        fixture.Predict(anchor, Entry("下一句也是中文。", "game/native.rpy:2#say"), Entry("English gap", "game/native.rpy:3#say"));
        await fixture.Draft.WaitForAsync("English gap");
        Assert.False(fixture.Draft.HasSeen(anchor.Text));
        Assert.False(fixture.Draft.HasSeen("下一句也是中文。"));
    }

    [Fact]
    public async Task ActualMonitorWakesForCurrentCaptureWithoutWaitingForPredictionOrPoll()
    {
        await using var fixture = new RuntimeFixture();
        fixture.StartMonitor();
        var wakeup = fixture.CurrentProgressWakeup;
        Assert.False(wakeup.IsCompleted);
        fixture.Capture(Anchor("first", "Current", "game/story.rpy:1#say"));
        Assert.True(wakeup.IsCompleted, "Capture must release the active monitor wait directly.");
        await fixture.Draft.WaitForAsync("Current", TimeSpan.FromSeconds(2));
        Assert.False(fixture.Draft.HasSeen("Flat obsolete next"));
    }

    [Fact]
    public async Task MatchingPredictionUsesCrossFileRouteAndSuppressesFlatNext()
    {
        await using var fixture = new RuntimeFixture();
        fixture.StartMonitor();
        var anchor = Anchor("first", "Current", "game/story.rpy:1#say");
        fixture.Capture(anchor);
        fixture.Predict(anchor, Entry("Cross-file next", "game/other.rpy:1#say"));
        await fixture.Draft.WaitForAsync("Cross-file next");
        await fixture.WaitForAppliedAsync("first");
        Assert.True(fixture.Draft.HasSeen("Current"));
        Assert.False(fixture.Draft.HasSeen("Flat obsolete next"));
    }

    [Fact]
    public async Task LatePredictionForOldCaptureCannotReplaceNewScreen()
    {
        await using var fixture = new RuntimeFixture();
        fixture.StartMonitor();
        var old = Anchor("old", "Current", "game/story.rpy:1#say");
        fixture.Capture(old);
        await fixture.Draft.WaitForAsync("Current");
        var latest = Anchor("latest", "Branch current", "game/branch.rpy:1#say");
        fixture.Capture(latest);
        fixture.Predict(old, Entry("Stale predicted sentence", "game/old.rpy:2#say"));
        fixture.Predict(latest, Entry("Actual new prediction", "game/branch.rpy:2#say"));
        await fixture.Draft.WaitForAsync("Actual new prediction");
        await fixture.WaitForAppliedAsync("latest");
        Assert.False(fixture.Draft.HasSeen("Stale predicted sentence"));
        Assert.False(fixture.TimelineHas("route_prediction_applied", "old"));
    }

    

    

    

    [Fact]
    public async Task RepeatedRpgTopUpsStayWithinTheInitialEventPageScope()
    {
        var entries = Enumerable.Range(0, 40).Select(index => new CatalogEntry(
            "dialogue", "Current page " + index, "", "data/Map001.json",
            "$.events[1].pages[0].list[" + index + "].parameters[0]"))
            .Concat(Enumerable.Range(0, 20).Select(index => new CatalogEntry(
                "dialogue", "Other page " + index, "", "data/Map001.json",
                "$.events[1].pages[1].list[" + index + "].parameters[0]")))
            .Concat(Enumerable.Range(0, 20).Select(index => new CatalogEntry(
                "dialogue", "Other event " + index, "", "data/Map001.json",
                "$.events[2].pages[0].list[" + index + "].parameters[0]"))).ToArray();
        await using var fixture = new RuntimeFixture(entries, GameEngineKind.RpgMakerMv);
        Assert.True(fixture.Index.TryResolveAnchor("dialogue", "Current page 0",
            "rpgm:Map001.json:event/1/page/0/list/0:dialogue", out var anchor));
        var plan = new TranslationRuntime.RuntimeForegroundPlan(anchor.Batch, 1, anchor.Ordinal);
        var candidates = new Dictionary<string, TranslationRuntime.RuntimeMissCandidate>();
        var completed = new HashSet<string>();
        var catalogCompleted = new HashSet<string>();
        long sequence = 0;
        foreach (var position in new[] { 0, 11, 22, 33, 39, 40 })
        {
            plan.AdvancePlaybackHead(position);
            fixture.Runtime.TopUpForegroundPlan(plan, candidates, completed, catalogCompleted, ref sequence);
        }
        Assert.Equal(40, plan.EndOrdinalExclusive);
        Assert.Equal(40, plan.NextWindowOrdinal);
        Assert.True(plan.Completed);
        Assert.Equal(40, candidates.Count);
        Assert.All(candidates.Values, candidate => Assert.StartsWith("Current page ", candidate.SourceText));
    }

    [Fact]
    public async Task CompletedLocalPagesContinueOnTheSameRealScreenPastTwoHundredLines()
    {
        await using var fixture = new RuntimeFixture(local: true);
        fixture.StartMonitor(); fixture.Playback(false);
        var anchor = Anchor("continuous", "Current", "game/story.rpy:1#say");
        static RoutePredictionEntry Sentence(int i) => Entry("Future " + (char)('a' + i / 26) + (char)('a' + i % 26),
            "game/continuous.rpy:" + (i + 1) + "#say");
        await fixture.WireCaptureAsync(anchor);
        await fixture.WirePageAsync(anchor, Enumerable.Range(0, 30).Select(Sentence).ToArray(), cursor: "cursor-0");
        for (var page = 1; page <= 7; page++)
        {
            using var request = await fixture.ReadContinuationAsync();
            var root = request.RootElement;
            Assert.Equal(anchor.MessageId, root.GetProperty("anchorId").GetString());
            Assert.Equal("cursor-" + (page - 1), root.GetProperty("cursor").GetString());
            await fixture.WirePageAsync(anchor, Enumerable.Range(page * 30, 30).Select(Sentence).ToArray(),
                page < 7 ? "cursor-" + page : "", page, root.GetProperty("id").GetString()!);
        }
        await fixture.Draft.WaitForAsync(Sentence(239).Text, TimeSpan.FromSeconds(5));
        Assert.All(Enumerable.Range(0, 240), i => Assert.Equal(1, fixture.Draft.CallCountFor(Sentence(i).Text)));
        Assert.False(fixture.Draft.HasSeen("Flat obsolete next"));
    }

    [Fact]
    public async Task SkipCancelsRequestedPageAndRejectsItsLateResponse()
    {
        await using var fixture = new RuntimeFixture(local: true);
        fixture.StartMonitor(); fixture.Playback(false);
        var old = Anchor("old-page", "Current", "game/story.rpy:1#say");
        await fixture.WireCaptureAsync(old);
        await fixture.WirePageAsync(old, [Entry("First future", "first")], "cursor");
        using var request = await fixture.ReadContinuationAsync();
        fixture.Playback(true);
        // The monitor must drain the retained skip-start edge before a response.
        await Task.Delay(100);
        await fixture.WirePageAsync(old, [Entry("Stale continued future", "stale")], "", 1,
            request.RootElement.GetProperty("id").GetString()!);
        var latest = Anchor("latest-page", "Branch current", "game/branch.rpy:1#say");
        await fixture.WireCaptureAsync(latest);
        await fixture.WirePageAsync(latest, [Entry("New actual future", "latest")]);
        fixture.Playback(false);
        await fixture.Draft.WaitForAsync("New actual future");
        Assert.False(fixture.Draft.HasSeen("Stale continued future"));
    }

    private static BridgeRuntimeTextObservation Anchor(string id, string text, string node) =>
        new(id, "dialogue", text, "renpy:" + node, node, node, "current", true, "offline-connection");

    

    [Fact]
    public async Task SlowRouteAdvancementRefillsAtFiveSentencesAndNeverGrowsToFiftyFiveAhead()
    {
        // Numeric suffixes intentionally become one reusable runtime template.
        // This scenario needs distinct translatable sentences for all 75 positions.
        static string Sentence(int index) => $"Sentence {(char)('A' + index / 26)}{(char)('A' + index % 26)}.";
        var catalog = Enumerable.Range(0, 75).Select(index => new CatalogEntry("dialogue", Sentence(index),
            "", "game/story.rpy", "line:" + (index + 1))).ToArray();
        await using var fixture = new RuntimeFixture(catalog);
        fixture.StartMonitor();
        fixture.Playback(false);
        void Show(int position)
        {
            var anchor = Anchor("position-" + position, Sentence(position), "game/story.rpy:" + (position + 1) + "#say");
            fixture.Capture(anchor);
            fixture.Predict(anchor, Enumerable.Range(position + 1, 33).Select(index =>
                Entry(Sentence(index), "game/story.rpy:" + (index + 1) + "#say")).ToArray());
        }
        Show(0);
        await fixture.Draft.WaitForAsync(Sentence(30), TimeSpan.FromSeconds(6));
        await fixture.WaitForCachedAsync(Sentence(30), "renpy:game/story.rpy:31#say");
        Assert.False(fixture.Draft.HasSeen(Sentence(31)), fixture.DebugSnapshot());
        for (var position = 1; position < 5; position++)
        {
            Show(position);
            await fixture.WaitForAppliedAsync("position-" + position);
            Assert.False(fixture.Draft.HasSeen(Sentence(31)), fixture.DebugSnapshot());
        }
        Show(5);
        await fixture.Draft.WaitForAsync(Sentence(35), TimeSpan.FromSeconds(6));
        Assert.False(fixture.Draft.HasSeen(Sentence(36)));
        Assert.Equal(1, fixture.Draft.CallCountFor(Sentence(30)));
    }

    [Fact]
    public async Task CaptureBetweenProgressDrainAndRouteApplicationKeepsTheRetainedWindow()
    {
        static string Sentence(int index) => $"Race sentence {(char)('A' + index / 26)}{(char)('A' + index % 26)}.";
        var catalog = Enumerable.Range(0, 75).Select(index => new CatalogEntry("dialogue", Sentence(index),
            "", "game/story.rpy", "line:" + (index + 1))).ToArray();
        await using var fixture = new RuntimeFixture(catalog);
        fixture.StartMonitor();
        fixture.Playback(false);
        void Show(int position)
        {
            var anchor = Anchor("race-position-" + position, Sentence(position), "game/story.rpy:" + (position + 1) + "#say");
            fixture.Capture(anchor);
            fixture.Predict(anchor, Enumerable.Range(position + 1, 33).Select(index =>
                Entry(Sentence(index), "game/story.rpy:" + (index + 1) + "#say")).ToArray());
        }
        Show(0);
        await fixture.WaitForAppliedAsync("race-position-0");
        await fixture.WaitForCachedAsync(Sentence(30), "renpy:game/story.rpy:31#say");

        // This synchronous status event follows draining/settling position 1,
        // but precedes its route lookup. A new capture here is still queued for
        // the next pass: force the real bridge/monitor interleaving without sleeps.
        var injected = 0;
        fixture.Runtime.StatusChanged += status =>
        {
            if (status.StartsWith("播放头已定位到 game/story.rpy 第 2 条；", StringComparison.Ordinal)
                && Interlocked.Exchange(ref injected, 1) == 0)
                Show(2);
        };
        Show(1);
        await fixture.WaitForAppliedAsync("race-position-2");
        Assert.Equal(1, Volatile.Read(ref injected));
        Assert.Equal("retained_window", fixture.TimelineOutcome("route_prediction_applied", "race-position-2"));
        Assert.False(fixture.Draft.HasSeen(Sentence(31)), fixture.DebugSnapshot());
        Show(5);
        await fixture.WaitForAppliedAsync("race-position-5");
        await fixture.Draft.WaitForAsync(Sentence(35));
        Assert.Equal("complete", fixture.TimelineOutcome("route_prediction_applied", "race-position-5"));
        Assert.False(fixture.Draft.HasSeen(Sentence(36)));
    }

    [Fact]
    public async Task NewBranchCaptureBetweenProgressDrainAndRouteApplicationStillReplacesTheRoute()
    {
        await using var fixture = new RuntimeFixture();
        fixture.StartMonitor();
        fixture.Playback(false);
        var first = Anchor("race-first", "Current", "game/story.rpy:1#say");
        fixture.Capture(first);
        fixture.Predict(first, Entry("Cross-file next", "game/other.rpy:1#say"));
        await fixture.WaitForAppliedAsync(first.MessageId);
        var injected = 0;
        var branch = Anchor("race-branch", "Branch current", "game/branch.rpy:1#say");
        fixture.Runtime.StatusChanged += status =>
        {
            if (status.StartsWith("播放头已定位到 game/other.rpy 第 1 条；", StringComparison.Ordinal)
                && Interlocked.Exchange(ref injected, 1) == 0)
            {
                fixture.Capture(branch);
                fixture.Predict(branch, Entry("Actual branch future", "game/branch.rpy:2#say"));
            }
        };
        var next = Anchor("race-next", "Cross-file next", "game/other.rpy:1#say");
        fixture.Capture(next);
        fixture.Predict(next, Entry("Obsolete next future", "game/other.rpy:2#say"));
        await fixture.WaitForAppliedAsync(branch.MessageId);
        await fixture.Draft.WaitForAsync("Actual branch future");
        Assert.Equal(1, Volatile.Read(ref injected));
        Assert.Equal("complete", fixture.TimelineOutcome("route_prediction_applied", branch.MessageId));
        Assert.False(fixture.TimelineHas("route_prediction_applied", next.MessageId));
        Assert.False(fixture.Draft.HasSeen("Obsolete next future"));
        Assert.True(fixture.TimelineFocusGeneration("route_prediction_applied", branch.MessageId)
            > fixture.TimelineFocusGeneration("route_prediction_applied", first.MessageId));
    }

    [Fact]
    public async Task CaptureBeforeFocusClassificationKeepsAPredictedCrossFileAdvanceInTheSameGeneration()
    {
        static string Sentence(int index) => $"Early race sentence {(char)('A' + index / 26)}{(char)('A' + index % 26)}.";
        static string Node(int index) => index == 0 ? "game/start.rpy:1#say" : "game/next.rpy:" + index + "#say";
        var catalog = Enumerable.Range(0, 75).Select(index => new CatalogEntry("dialogue", Sentence(index),
            "", index == 0 ? "game/start.rpy" : "game/next.rpy", "line:" + Math.Max(1, index))).ToArray();
        await using var fixture = new RuntimeFixture(catalog);
        fixture.StartMonitor();
        fixture.Playback(false);
        void Show(int position)
        {
            var anchor = Anchor("early-position-" + position, Sentence(position), Node(position));
            fixture.Capture(anchor);
            fixture.Predict(anchor, Enumerable.Range(position + 1, 33).Select(index =>
                Entry(Sentence(index), Node(index))).ToArray());
        }
        Show(0);
        await fixture.WaitForAppliedAsync("early-position-0");
        await fixture.WaitForCachedAsync(Sentence(30), "renpy:" + Node(30));
        // Record(progress_resolved) follows the direct queue drain and precedes
        // route/focus classification. Hold its existing enqueue gate until the
        // first capture is drained, then inject the next occurrence atomically.
        fixture.CaptureBeforeFocusClassification(() => Show(1), () => Show(2));
        await fixture.WaitForAppliedAsync("early-position-2");
        Assert.Equal("retained_window", fixture.TimelineOutcome("route_prediction_applied", "early-position-2"));
        Assert.Equal(fixture.TimelineFocusGeneration("route_prediction_applied", "early-position-0"),
            fixture.TimelineFocusGeneration("route_prediction_applied", "early-position-2"));
        Assert.False(fixture.Draft.HasSeen(Sentence(31)), fixture.DebugSnapshot());
    }

    [Fact]
    public async Task EmptyRouteCapturesCannotReplaceTheValidRoute()
    {
        await using var fixture = new RuntimeFixture();
        var anchor = Anchor("valid", "Current", "game/story.rpy:1#say");
        fixture.Capture(anchor);
        fixture.Predict(anchor, Entry("Future on route", "game/other.rpy:2#say"));
        fixture.Capture(anchor with { MessageId = "empty", Text = " \r\n " });
        var screen = new[] { new TranslationRuntime.RuntimeProgressEntry(anchor.Kind, anchor.Text, anchor.Context, anchor.Location) };
        Assert.Equal(anchor.MessageId, fixture.RouteInbox.Match(screen, DateTimeOffset.UtcNow)!.Anchor.MessageId);
        Assert.NotNull(fixture.RouteInbox.Match(screen, DateTimeOffset.UtcNow)!.Prediction);
    }

    [Fact]
    public async Task DisconnectClearsTheQueuedCaptureGuard()
    {
        await using var fixture = new RuntimeFixture();
        fixture.Playback(false);
        fixture.Capture(Anchor("queued", "Current", "game/story.rpy:1#say"));
        var stale = new[] { new TranslationRuntime.RuntimeProgressEntry("dialogue", "Previous", "", "") };
        Assert.Null(fixture.RouteInbox.Match(stale, DateTimeOffset.UtcNow, out var pending));
        Assert.True(pending);
        fixture.Disconnect();
        Assert.Null(fixture.RouteInbox.Match(stale, DateTimeOffset.UtcNow, out var disconnected));
        Assert.False(disconnected);
    }

    private static RoutePredictionEntry Entry(string text, string node) =>
        new("dialogue", text, "renpy:" + node, node, "current/jump");

    private sealed class RuntimeFixture : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(),
            "runtime-route-tests-" + Guid.NewGuid().ToString("N"));
        private readonly TranslationTimeline _timeline;
        private bool _monitorStarted;

        public RuntimeFixture(CatalogEntry[]? entries = null, GameEngineKind engine = GameEngineKind.RenPy, bool local = false)
        {
            Directory.CreateDirectory(_directory);
            var data = Path.Combine(_directory, "LiveTranslatorData");
            Directory.CreateDirectory(data);
            var settings = new AppSettings { PrimaryTranslationEngine = "test", WorkerParallelism = 3 };
            if (local) { settings.PrimaryTranslationEngine = "offline"; settings.OfflineTranslationModel = "hy-mt2"; }
            var cache = new TranslationCache(Path.Combine(data, "translations.json"));
            // Scheduling assertions need the entire isolated scenario; production
            // 300-event rotation has its own tests and must not erase our evidence.
            _timeline = new TranslationTimeline(Path.Combine(data, "timeline.jsonl"), maximumEntries: 10_000);
            ITranslationProvider provider = Draft;
            var coordinator = new TranslationCoordinator(cache, provider, settings,
                minimumRequestInterval: TimeSpan.Zero, timeline: _timeline);
            var server = new BridgeServer(coordinator, timeline: _timeline);
            var debugPath = Path.Combine(data, "debug.log");
            var log = new StreamWriter(debugPath);
            var game = new GameInfo(engine, Path.Combine(_directory, "never-launched.exe"),
                _directory, data, "offline-test");
            var constructor = typeof(TranslationRuntime).GetConstructors(
                BindingFlags.Instance | BindingFlags.NonPublic).Single();
            Runtime = (TranslationRuntime)constructor.Invoke(
                [coordinator, server, _timeline, log, debugPath, data, game, cache, settings]);
            entries ??=
            [
                new("dialogue", "Current", "", "game/story.rpy", "line:1"),
                new("dialogue", "Flat obsolete next", "", "game/story.rpy", "line:2"),
                new("dialogue", "Cross-file next", "", "game/other.rpy", "line:1"),
                new("dialogue", "Future on route", "", "game/other.rpy", "line:2"),
                new("dialogue", "Branch current", "", "game/branch.rpy", "line:1"),
            ];
            Index = new CatalogSourceBatchIndex(entries);
            if (engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
                RpgMakerCommandFixture.Write(_directory, entries);
            SetField("_catalogEntries", entries);
            SetField("_catalogSourceBatchIndex", Index);
        }

        public TranslationRuntime Runtime { get; }
        public CatalogSourceBatchIndex Index { get; }
        public ObservedProvider Draft { get; } = new(blockUntilCancelled: false);
        public ObservedProvider Final { get; } = new(blockUntilCancelled: true);
        public RuntimeRoutePredictionInbox RouteInbox => (RuntimeRoutePredictionInbox)GetField("_routePredictions")!;
        public Task CurrentProgressWakeup => ((RuntimeProgressSignal)GetField("_progressSignal")!).WaitTask;
        public string DebugSnapshot()
        {
            _timeline.Flush();
            using var stream = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return string.Join("\n", reader.ReadToEnd().Split('\n').TakeLast(15));
        }

        public void StartMonitor()
        {
            Assert.False(_monitorStarted);
            _monitorStarted = true;
            var server = (BridgeServer)GetField("_server")!;
            server.ValidateBridgeProcess = _ => true;
            server.ConnectionStateObserved += state => { if (state.Connected) _testConnection = state.ConnectionId; };
            var port = server.Start();
            _testPeer = new System.Net.Sockets.TcpClient("127.0.0.1", port);
            var hello = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"bridge_hello\",\"pid\":" + Environment.ProcessId + "}\n");
            _testPeer.GetStream().Write(hello);
            server.FirstReady.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            var cancellation = (CancellationTokenSource)GetField("_runtimeMissMonitorCancellation")!;
            var monitor = (Task)Invoke("MonitorRuntimeMissesAsync", cancellation.Token)!;
            SetField("_runtimeMissMonitorTask", monitor);
        }

        private StreamReader? _wireReader;
        private StreamWriter? _wireWriter;
        private Task SendWireAsync(object message)
        {
            _wireWriter ??= new StreamWriter(_testPeer!.GetStream(), new System.Text.UTF8Encoding(false), leaveOpen: true)
                { AutoFlush = true, NewLine = "\n" };
            return _wireWriter.WriteLineAsync(JsonSerializer.Serialize(message));
        }
        public Task WireCaptureAsync(BridgeRuntimeTextObservation anchor) => SendWireAsync(new
        {
            type = "capture", id = anchor.MessageId, kind = anchor.Kind, text = anchor.Text,
            context = anchor.Context, node_id = anchor.NodeId, branch_path = anchor.BranchPath, route_anchor = true,
        });
        public Task WirePageAsync(BridgeRuntimeTextObservation anchor, RoutePredictionEntry[] entries,
            string cursor = "", int page = 0, string requestId = "") => SendWireAsync(new
        {
            type = "prediction", version = 1, anchorId = anchor.MessageId, anchorKind = anchor.Kind,
            anchorText = anchor.Text, anchorContext = anchor.Context, anchorLocation = anchor.Location,
            entries, cursor, page, requestId, truncated = cursor.Length > 0, reason = cursor.Length > 0 ? "text_limit" : "complete",
        });
        public async Task<JsonDocument> ReadContinuationAsync()
        {
            _wireReader ??= new StreamReader(_testPeer!.GetStream(), System.Text.Encoding.UTF8, leaveOpen: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var line = await _wireReader.ReadLineAsync(timeout.Token);
                Assert.NotNull(line);
                var message = JsonDocument.Parse(line);
                if (message.RootElement.GetProperty("type").GetString() == "prediction_continue") return message;
                message.Dispose();
            }
        }
        private System.Net.Sockets.TcpClient? _testPeer;
        private string _testConnection = "offline-connection";

        public void Capture(BridgeRuntimeTextObservation observation) =>
            Invoke("BridgeRuntimeTextObserved", observation with { ConnectionId = _testConnection });
        public void SeedCache(string text, string context) =>
            ((TranslationCache)GetField("_cache")!).Set("en", "zh-CN", "dialogue", context, text, "旧译文 " + text);
        public void Playback(bool skipping) => Invoke("BridgePlaybackStateObserved", new BridgePlaybackState(skipping, _testConnection));
        public void Disconnect() => Invoke("BridgeConnectionStateObserved", new BridgeConnectionState(_testConnection, false));
        public void Predict(BridgeRuntimeTextObservation anchor, params RoutePredictionEntry[] entries) =>
            Invoke("BridgeRoutePredictionObserved", new BridgeRoutePrediction(anchor with { ConnectionId = _testConnection }, entries, false, "complete"));

        public async Task WaitForCachedAsync(string text, string context)
        {
            var cache = (TranslationCache)GetField("_cache")!;
            var timeout = Stopwatch.StartNew();
            while (!cache.TryGet("en", "zh-CN", "dialogue", context, text, out _))
            {
                if (timeout.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException("Route result was not committed");
                await Task.Delay(10);
            }
        }

        public async Task WaitForAppliedAsync(string anchorId)
        {
            var timeout = Stopwatch.StartNew();
            while (!TimelineHas("route_prediction_applied", anchorId))
            {
                if (timeout.Elapsed > TimeSpan.FromSeconds(3))
                    throw new TimeoutException("Route was never applied: " + anchorId);
                await Task.Delay(10);
            }
        }

        public bool TimelineHas(string eventName, string anchorId)
        {
            _timeline.Flush();
            if (!File.Exists(_timeline.Path)) return false;
            using var stream = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                using var row = JsonDocument.Parse(line);
                if (row.RootElement.TryGetProperty("event", out var kind) && kind.GetString() == eventName
                    && row.RootElement.TryGetProperty("bridgeMessageId", out var id) && id.GetString() == anchorId)
                    return true;
            }
            return false;
        }

        public string? TimelineOutcome(string eventName, string anchorId) =>
            TimelineField(eventName, anchorId, "outcome")?.GetString();

        public long? TimelineFocusGeneration(string eventName, string anchorId) =>
            TimelineField(eventName, anchorId, "focusGeneration")?.GetInt64();

        private JsonElement? TimelineField(string eventName, string anchorId, string field)
        {
            _timeline.Flush();
            using var stream = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                using var row = JsonDocument.Parse(line);
                if (row.RootElement.GetProperty("event").GetString() == eventName
                    && row.RootElement.TryGetProperty("bridgeMessageId", out var id) && id.GetString() == anchorId)
                    return row.RootElement.GetProperty(field).Clone();
            }
            return null;
        }

        public void CaptureBeforeFocusClassification(Action first, Action next)
        {
            var gate = typeof(TranslationTimeline).GetField("_enqueueGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_timeline)!;
            lock (gate)
            {
                first();
                Assert.True(SpinWait.SpinUntil(() => (int)GetField("_directRuntimeProgressCount")! == 0,
                    TimeSpan.FromSeconds(3)), "Monitor did not drain the capture before focus classification.");
                next();
            }
        }

        private object? GetField(string name) => typeof(TranslationRuntime)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime);
        private void SetField(string name, object value) => typeof(TranslationRuntime)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, value);
        private object? Invoke(string name, params object[] arguments) => typeof(TranslationRuntime)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Runtime, arguments);

        public async ValueTask DisposeAsync()
        {
            _testPeer?.Dispose();
            await Runtime.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class ObservedCall
    {
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ObservedProvider(bool blockUntilCancelled) : ITranslationProvider
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<ObservedCall>> _calls = new();
        private readonly ConcurrentDictionary<string, int> _counts = new();
        public string DisplayName => blockUntilCancelled ? "Offline waiting final" : "Offline instant draft";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public bool HasSeen(string text) => _calls.TryGetValue(text, out var call) && call.Task.IsCompleted;
        public int CallCountFor(string text) => _counts.GetValueOrDefault(text);
        public Task<ObservedCall> WaitForAsync(string text, TimeSpan? timeout = null) =>
            _calls.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                .WaitAsync(timeout ?? TimeSpan.FromSeconds(3));

        public async Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            var registrations = new List<CancellationTokenRegistration>();
            foreach (var item in items)
            {
                var observed = new ObservedCall();
                registrations.Add(cancellationToken.Register(() => observed.Cancelled.TrySetResult()));
                _counts.AddOrUpdate(item.Text, 1, (_, count) => count + 1);
                _calls.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
                    .TrySetResult(observed);
            }
            try
            {
                if (blockUntilCancelled)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return items.ToDictionary(item => item.Id, item => "草稿 " + item.Text);
            }
            finally
            {
                foreach (var registration in registrations) registration.Dispose();
            }
        }
    }
}
