using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed partial class RpgMakerScreenRuntimeTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(64)]
    public void ParserAndSelectorKeepTheWholePageAndAnchorItsFirstReliableLine(int count)
    {
        var screen = Page(1, 1, Enumerable.Range(1, count).Select(i => Row("Line " + i, i)).ToArray());
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(screen), out var parsed));
        var batch = new CatalogSourceBatch("www/data/Map001.json", Enumerable.Range(1, count)
            .Select(i => new CatalogPositionedEntry(i - 1, Entry("Line " + i, i))).ToArray());
        var resolved = parsed.Select((value, i) => new TranslationRuntime.RuntimeResolvedProgressEntry(value,
            new CatalogSourceAnchor(batch, i, true), i)).ToArray();
        Assert.Equal(count, TranslationRuntime.SelectCurrentScreenProgress(resolved).Count);
        Assert.Equal(0, TranslationRuntime.SelectForegroundAnchor(resolved, null, true)!.Ordinal);
    }

    [Fact]
    public void FileTailKeepsAnAtomicPageBeyondTheLegacyElevenRowBudget()
    {
        using var files = new Files();
        var screen = Page(1, 1, Enumerable.Range(1, 64).Select(i => Row("Line " + i, i)).ToArray());
        var path = Path.Combine(files.Directory, "progress.tsv");
        File.WriteAllText(path, FileRow(screen) + "\n");
        var state = new TranslationRuntime.RuntimeProgressTailState();
        var actual = TranslationRuntime.ReadRuntimeProgressUpdates(path, state);
        Assert.Equal(64, actual.Count);
        Assert.Single(actual.Select(value => (value.ScreenId, value.ScreenRevision)).Distinct());
        File.AppendAllText(path, FileRow(Page(2, 2)) + "\n");
        var clear = Assert.Single(TranslationRuntime.ReadRuntimeProgressUpdates(path, state));
        Assert.Equal("screen", clear.Kind);
        Assert.Empty(clear.Text);
    }

    [Theory]
    [InlineData("{\"screen_id\":\"rpgm:s:1\",\"screen_revision\":1,\"entries\":[{\"kind\":\"dialogue\",\"text\":\"ok\",\"location\":\"rpgm:Map001.json:event/1/page/0/list/1:dialogue\"},{\"kind\":\"dialogue\",\"text\":\"bad\",\"location\":\"renpy:bad\"}]}")]
    [InlineData("{\"screen_id\":\"renpy:s:1\",\"screen_revision\":1,\"entries\":[]}")]
    [InlineData("{\"screen_id\":\"rpgm:s:1\",\"screen_revision\":9007199254740992,\"entries\":[]}")]
    public void InvalidSnapshotIsRejectedAsAWhole(string json)
    {
        Assert.False(RpgMakerScreenProtocol.TryParse(json, "", out _));
        Assert.False(TranslationRuntime.TryParseRuntimeProgressEntries("v2\tscreen\t" + Encode(json), out var rows));
        Assert.Empty(rows);
    }

    [Fact]
    public void OversizePageAndIncompleteFileRowDoNotExposePartialEntries()
    {
        Assert.False(RpgMakerScreenProtocol.TryParse(Json(Page(1, 1,
            Enumerable.Range(1, 65).Select(i => Row("Line " + i, i)).ToArray())), "", out _));
        Assert.False(RpgMakerScreenProtocol.TryParse(Json(Page(1, 1, Row(new string('x', 50000), 1), Row("extra", 2))), "", out _));
        using var files = new Files();
        var path = Path.Combine(files.Directory, "progress.tsv");
        var row = FileRow(Page(1, 1, Row("First", 1), Row("Second", 2)));
        File.WriteAllText(path, row[..(row.Length / 2)]);
        var state = new TranslationRuntime.RuntimeProgressTailState();
        Assert.Empty(TranslationRuntime.ReadRuntimeProgressUpdates(path, state));
        File.AppendAllText(path, row[(row.Length / 2)..] + "\n");
        Assert.Equal(2, TranslationRuntime.ReadRuntimeProgressUpdates(path, state).Count);
    }

    [Fact]
    public void LatestSnapshotSupersedesEarlierPageButLegacyFastForwardStillKeepsOnlyTheHead()
    {
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(Page(1, 1, Row("Old", 1))), out var old));
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(Page(2, 2, Row("New first", 20), Row("New last", 21))), out var current));
        var merged = TranslationRuntime.MergeCurrentScreenProgress(
            old.Select((row, i) => new TranslationRuntime.RuntimeResolvedProgressEntry(row, null, i)).ToArray(),
            current.Select((row, i) => new TranslationRuntime.RuntimeResolvedProgressEntry(row, null, i + 1)).ToArray());
        Assert.Equal(["New first", "New last"], merged.Select(row => row.Observation.Text));
        var legacy = new[] { "Old", "New" }.Select((text, i) => new TranslationRuntime.RuntimeResolvedProgressEntry(
            new("dialogue", text, "", "game/scene.rpy:" + i), null, i)).ToArray();
        Assert.Equal("New", Assert.Single(TranslationRuntime.SelectCurrentScreenProgress(legacy)).Observation.Text);
    }

    [Fact]
    public void InboxPreventsLateFileOrSocketPagesAndRetiredSessionsFromWinning()
    {
        var inbox = new TranslationRuntime.RuntimeRpgMakerScreenInbox();
        var newer = Parse(Page(2, 20, Row("Current", 20)), "connection");
        Assert.True(inbox.Offer(newer));
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(Page(1, 10, Row("Late old", 1))), out var old));
        Assert.Equal("Current", Assert.Single(inbox.TakeLatest(old)!.Entries).Text);
        Assert.False(inbox.Offer(Parse(Page(1, 10, Row("Late old", 1)), "connection")));
        Assert.True(inbox.Offer(Parse(Page(3, 21, Row("Same session next", 30)), "connection")));
        inbox.Disconnect("connection");
        Assert.Null(inbox.TakeLatest([]));
        var nextSession = Page(1, 1, Row("New game", 1)) with { screen_id = "rpgm:second:1" };
        Assert.True(inbox.Offer(Parse(nextSession, "new-connection")));
        Assert.Equal("New game", Assert.Single(inbox.TakeLatest(old)!.Entries).Text);
        Assert.Null(inbox.TakeLatest(old));
        Assert.False(inbox.Offer(newer with { ConnectionId = "old-connection" }));
        Assert.Null(inbox.TakeLatest([]));
    }

    [Fact]
    public async Task ActualRuntimeSubmitsEveryUncachedPageLineAndChoiceThenContinuesTheSourceSuffix()
    {
        var entries = Enumerable.Range(1, 45).Select(i => Entry("Story line " + i, i)).ToArray();
        await using var fixture = new Fixture(entries);
        fixture.Seed("Story line 3");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Story line 1", 1), Row("Story line 2", 2), Row("Story line 3", 3),
            Row("First choice", 4, "menu"), Row("Second choice", 4, "menu")));
        await fixture.WaitCached("Story line 30");
        Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Story line 1"));
        Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Story line 2"));
        Assert.DoesNotContain("Story line 3", fixture.Provider.Starts);
        Assert.Contains("First choice", fixture.Provider.Starts);
        Assert.Contains("Second choice", fixture.Provider.Starts);
        Assert.True(Array.IndexOf(fixture.Provider.Starts, "Story line 1") < Array.IndexOf(fixture.Provider.Starts, "Story line 4"));
        fixture.SaveTrace("whole-page-current-and-suffix.json");
    }

    [Fact]
    public async Task JumpToAnUntranslatedPageCancelsOldWorkAndLateOldPayloadCannotRefillCurrent()
    {
        var entries = Enumerable.Range(1, 35).Select(i => Entry("Story line " + i, i)).ToArray();
        await using var fixture = new Fixture(entries, blocked: "Story line 1");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Story line 1", 1), Row("Story line 2", 2)));
        await fixture.Provider.WaitStarted("Story line 1");
        await fixture.Send(Page(2, 2, Row("Story line 20", 20), Row("Story line 21", 21), Row("Story line 22", 22)));
        await fixture.Provider.WaitCancelled("Story line 1");
        await fixture.WaitCached("Story line 35");
        await fixture.Send(Page(1, 1, Row("Story line 1", 1), Row("Story line 2", 2)));
        fixture.WriteProgress(Page(1, 1, Row("Story line 1", 1), Row("Story line 2", 2)));
        fixture.Wake();
        await fixture.WaitPoll();
        Assert.False(fixture.Cached("Story line 1"));
        var currentAt = Array.FindIndex(fixture.Provider.Starts, text => text is "Story line 20" or "Story line 21" or "Story line 22");
        Assert.True(currentAt >= 0);
        Assert.DoesNotContain("Story line 1", fixture.Provider.Starts.Skip(currentAt));
        Assert.DoesNotContain("Story line 2", fixture.Provider.Starts.Skip(currentAt));
        var currentAndSuffix = fixture.Provider.Starts.Skip(currentAt).Where(text => text.StartsWith("Story line ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["Story line 20", "Story line 21", "Story line 22"], currentAndSuffix.Take(3).OrderBy(text => text));
        Assert.Equal(Enumerable.Range(23, 13).Select(i => "Story line " + i), currentAndSuffix.Skip(3));
        foreach (var text in new[] { "Story line 20", "Story line 21", "Story line 22" })
            Assert.Equal("Story line 20 Story line 21 Story line 22",
                Assert.Single(fixture.Provider.Items.Where(item => item.Text == text)).GameContext!.Utterance);
        fixture.SaveTrace("page-jump-cancellation-and-late-old.json");
    }

    [Fact]
    public async Task EmptyPageImmediatelyRevokesBlockedCurrentWithoutWaitingForSeekSettlement()
    {
        await using var fixture = new Fixture([Entry("Blocked first", 1), Entry("Old following", 2)], blocked: "Blocked first");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Blocked first", 1)));
        await fixture.Provider.WaitStarted("Blocked first");
        await fixture.Send(Page(2, 2));
        await fixture.Provider.WaitCancelled("Blocked first");
        await fixture.WaitEvent("screen_cleared");
        Assert.False(fixture.Cached("Blocked first"));
        Assert.DoesNotContain("Old following", fixture.Provider.Starts);
        fixture.SaveTrace("empty-page-revokes-current.json");
    }

    public static IEnumerable<object[]> ActualReportedPages()
    {
        yield return ["grate", new[] { @"\nr<\C[9]\N[1]>This old grate is rusted shut. I can't imagine wanting", "to go in there anyway. I bet this is here for a reason." }];
        yield return ["peach", new[] { "Peach Towers Property Management:", "Closed this week for Chud fumigation. See you all soon,", "and have your rent." }];
        yield return ["nora", new[] { @"\n<\C[4]\N[6]>Oh, hey. Was wondering when you were going to drop by.", "I'm Nora. This is my shop. Annica is in the back. She", "does the heavy lifting." }];
    }

    [Theory]
    [MemberData(nameof(ActualReportedPages))]
    public async Task ActualReportedFragmentsAllReachTheCacheThroughProductionRuntime(string name, string[] texts)
    {
        await using var fixture = new Fixture(texts.Select((text, i) => Entry(text, i + 1)).ToArray());
        await fixture.Start();
        await fixture.Send(Page(1, 1, texts.Select((text, i) => Row(text, i + 1)).ToArray()));
        foreach (var text in texts) await fixture.WaitCached(text);
        Assert.Equal(texts.Length, fixture.Provider.Starts.Length);
        fixture.SaveTrace("actual-" + name + "-all-fragments.json");
    }

    [Fact]
    public async Task SamePageAppendingRowsAndChoicesDoesNotCancelItsActivePrefix()
    {
        await using var fixture = new Fixture([], blocked: "Visible prefix");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Visible prefix", 1)));
        await fixture.Provider.WaitStarted("Visible prefix");
        await fixture.Send(Page(1, 2, Row("Visible prefix", 1), Row("Appended suffix", 2), Row("Appended choice", 3, "menu")));
        await fixture.WaitResolved("Appended suffix");
        Assert.False(fixture.Provider.HasCancelled("Visible prefix"));
        fixture.Provider.Release.TrySetResult();
        await fixture.WaitCached("Visible prefix");
        await fixture.WaitCached("Appended suffix");
        Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Visible prefix"));
        Assert.Contains("Appended choice", fixture.Provider.Starts);
        fixture.SaveTrace("same-page-append-retains-active-prefix.json");
    }

    [Fact]
    public async Task ExplicitOfflineModeContinuesPastTheStaticThirtyLineWindowAfterAWholePageHead()
    {
        var entries = new[] { new CatalogEntry("dialogue", "Old unrelated", "", "www/data/Map001.json", "$.events[0].pages[0].list[1].parameters[0]") }
            .Concat(Enumerable.Range(1, 95).Select(i => Entry("Continuous line " + i, i))).ToArray();
        await using var fixture = new Fixture(entries, blocked: "Old unrelated");
        await fixture.Start(continuous: true);
        await fixture.Provider.WaitStarted("Old unrelated");
        await fixture.Send(Page(1, 1, Row("Continuous line 1", 1), Row("Continuous line 2", 2), Row("Continuous line 3", 3)));
        await fixture.Provider.WaitCancelled("Old unrelated");
        await fixture.WaitCached("Continuous line 95");
        var current = Array.IndexOf(fixture.Provider.Starts, "Continuous line 1");
        Assert.True(current >= 0);
        Assert.DoesNotContain("Old unrelated", fixture.Provider.Starts.Skip(current));
        Assert.All(Enumerable.Range(1, 95), i => Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Continuous line " + i)));
        fixture.SaveTrace("whole-page-offline-continuous-95.json");
    }

    [Fact]
    public async Task ReplacedSocketCannotActivateAnOlderSessionEvenWithAHigherRevision()
    {
        await using var fixture = new Fixture([]);
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("First connection", 1)));
        await fixture.WaitCached("First connection");
        var oldWriter = fixture.Writer;
        await fixture.ReplaceConnection();
        await fixture.Send(Page(1, 1, Row("New connection", 1)) with { screen_id = "rpgm:second:1" });
        await fixture.WaitCached("New connection");
        await oldWriter.WriteLineAsync(Json(Page(2, 999, Row("Stale old socket", 2))));
        await fixture.WaitCaptured("rpgm:test:2@999");
        // The server has consumed the old packet; the Runtime connection guard
        // rejects it before it can offer any old session to the inbox.
        Assert.False(fixture.Cached("Stale old socket"));
        Assert.DoesNotContain("Stale old socket", fixture.Provider.Starts);
        fixture.SaveTrace("old-socket-after-session-replacement.json");
    }

    [Fact]
    public async Task CoalescedFirstClearAndLateMissFlushCannotRebuildCurrentDialogueOrChoices()
    {
        await using var fixture = new Fixture([]);
        await fixture.Start(deferMonitor: true);
        await fixture.Send(Page(1, 1, Row("Retired dialogue", 1), Row("Retired choice", 2, "menu")));
        await fixture.Send(Page(2, 2));
        await fixture.WaitLatest("rpgm:test:2", 2);
        fixture.WriteMiss("dialogue", "Retired dialogue");
        fixture.WriteMiss("menu", "Retired choice");
        fixture.WriteMiss("ui", "Compatible first marker");
        fixture.StartMonitor();
        await fixture.Provider.WaitStarted("Compatible first marker");
        await fixture.WaitEvent("screen_cleared");
        Assert.False(fixture.MissBuffered("Retired dialogue"));
        Assert.False(fixture.MissBuffered("Retired choice"));
        Assert.DoesNotContain("Retired dialogue", fixture.Provider.Starts);
        Assert.DoesNotContain("Retired choice", fixture.Provider.Starts);

        fixture.WriteMiss("dialogue", "Late retired dialogue");
        fixture.WriteMiss("menu", "Late retired choice");
        fixture.WriteMiss("ui", "Compatible second marker");
        fixture.Wake();
        // A distinct legacy UI request confirms that the complete late miss
        // inventory was consumed, without a sleep-based absence assertion.
        await fixture.Provider.WaitStarted("Compatible second marker");
        Assert.False(fixture.MissBuffered("Late retired dialogue"));
        Assert.False(fixture.MissBuffered("Late retired choice"));
        Assert.DoesNotContain("Late retired dialogue", fixture.Provider.Starts);
        Assert.DoesNotContain("Late retired choice", fixture.Provider.Starts);
        Assert.Equal(6, fixture.MissInventoryCount);
        Assert.True(fixture.IsLatest("rpgm:test:2", 2));
        fixture.SaveTrace("clear-rejects-initial-and-late-miss-history.json");
    }

    [Fact]
    public async Task LegacySessionWithoutWholePageProtocolStillAdmitsDialogueAndMenuMisses()
    {
        await using var fixture = new Fixture([]);
        fixture.WriteMiss("dialogue", "Legacy visible dialogue");
        fixture.WriteMiss("menu", "Legacy visible choice");
        await fixture.Start();
        await fixture.Provider.WaitStarted("Legacy visible dialogue");
        await fixture.Provider.WaitStarted("Legacy visible choice");
        Assert.True(fixture.MissBuffered("Legacy visible dialogue"));
        Assert.True(fixture.MissBuffered("Legacy visible choice"));
        fixture.SaveTrace("legacy-miss-compatibility-preserved.json");
    }

    [Fact]
    public async Task FirstWholePageCancelsAnAlreadyAdmittedLegacyMissOutsideThatPage()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 30).Select(i => Entry("New page line " + i, i)).ToArray(),
            blocked: "Already admitted old miss");
        fixture.WriteMiss("dialogue", "Already admitted old miss");
        await fixture.Start();
        await fixture.Provider.WaitStarted("Already admitted old miss");
        await fixture.Send(Page(1, 1, Row("New page line 1", 1), Row("New page line 2", 2)));
        await fixture.Provider.WaitCancelled("Already admitted old miss");
        await fixture.WaitCached("New page line 30");
        Assert.False(fixture.Cached("Already admitted old miss"));
        Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Already admitted old miss"));
        Assert.All(Enumerable.Range(1, 30), i => Assert.Contains("New page line " + i, fixture.Provider.Starts));
        fixture.SaveTrace("first-page-cancels-already-admitted-legacy-miss.json");
    }

    [Fact]
    public async Task FirstWholePageRemovesOldMissButRetainsTheActiveSafeLookaheadIntersection()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 30).Select(i => Entry("Buffered line " + i, i)).ToArray(),
            blocked: "Buffered line 2");
        await fixture.Start();
        await fixture.SendLegacy("Buffered line 1", 1);
        await fixture.Provider.WaitStarted("Buffered line 2");
        fixture.WriteMiss("dialogue", "Queued obsolete legacy miss");
        fixture.Wake();
        await fixture.WaitMissBuffered("Queued obsolete legacy miss");
        await fixture.Send(Page(1, 1, Row("Buffered line 1", 1), Row("Buffered line 2", 2)));
        await fixture.WaitResolved("Buffered line 2");
        Assert.False(fixture.Provider.HasCancelled("Buffered line 2"));
        fixture.Provider.Release.TrySetResult();
        await fixture.WaitCached("Buffered line 30");
        Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Buffered line 2"));
        Assert.DoesNotContain("Queued obsolete legacy miss", fixture.Provider.Starts);
        Assert.False(fixture.Cached("Queued obsolete legacy miss"));
        fixture.SaveTrace("first-page-retains-safe-lookahead-removes-miss.json");
    }

    private sealed record WireRow(string kind, string text, string context, string location,
        string speaker_key = "", string speaker_display = "");
    private sealed record WirePage(string screen_id, long screen_revision, WireRow[] entries, string type = "capture_screen");
    private static WireRow Row(string text, int command, string kind = "dialogue") => new(kind, text, "",
        "rpgm:Map001.json:event/1/page/0/list/" + command + ":" + (kind == "menu" ? "choice/0" : "dialogue"));
    private static WirePage Page(int page, long revision, params WireRow[] entries) => new("rpgm:test:" + page, revision, entries);
    private static CatalogEntry Entry(string text, int command) => new("dialogue", text, "", "www/data/Map001.json",
        "$.events[1].pages[0].list[" + command + "].parameters[0]");
    private static string Json(WirePage screen) => JsonSerializer.Serialize(screen);
    private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    private static string FileRow(WirePage screen) => "v2\tscreen\t" + Encode(Json(screen));
    private static BridgeRuntimeScreenObservation Parse(WirePage screen, string connection)
    { Assert.True(RpgMakerScreenProtocol.TryParse(Json(screen), connection, out var parsed)); return parsed; }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Files _files = new();
        private readonly BridgeServer _server;
        private readonly TranslationTimeline _timeline;
        private TcpClient? _client;
        private StreamWriter? _writer;
        private readonly List<TcpClient> _oldClients = [];
        private readonly List<StreamWriter> _oldWriters = [];
        private readonly string _data;
        private int _port;
        public Fixture(CatalogEntry[] entries, string blocked = "")
        {
            RpgMakerCommandFixture.Write(_files.Directory, entries);
            _data = Path.Combine(_files.Directory, "LiveTranslatorData");
            Directory.CreateDirectory(_data);
            var settings = new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN", PrimaryTranslationEngine = "offline",
                OfflineTranslationModel = "hy-mt2", WorkerParallelism = 1 };
            Cache = new(Path.Combine(_data, "translations.json"));
            Provider = new(blocked);
            _timeline = new(Path.Combine(_data, "timeline.jsonl"), maximumEntries: 10000);
            var coordinator = new TranslationCoordinator(Cache, Provider, settings, minimumRequestInterval: TimeSpan.Zero, timeline: _timeline);
            _server = new(coordinator, timeline: _timeline);
            var game = new GameInfo(GameEngineKind.RpgMakerMv, Path.Combine(_files.Directory, "never-launched.exe"), _files.Directory, _data, "isolated");
            Runtime = (TranslationRuntime)typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single()
                .Invoke([coordinator, _server, _timeline, TextWriter.Null, Path.Combine(_data, "debug.log"), _data, game, Cache, settings]);
            Set("_catalogEntries", entries);
            Set("_catalogSourceBatchIndex", new CatalogSourceBatchIndex(entries));
            _server.ValidateBridgeProcess = _ => true;
        }
        public TranslationRuntime Runtime { get; }
        public TranslationCache Cache { get; }
        public ControlledProvider Provider { get; }
        public StreamWriter Writer => _writer!;
        private void Set(string field, object value) => typeof(TranslationRuntime).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, value);
        public async Task Start(bool continuous = false, bool deferMonitor = false)
        {
            _port = _server.Start();
            _client = new("127.0.0.1", _port);
            _writer = new(_client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await _writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":" + Environment.ProcessId + "}");
            await _server.FirstReady.WaitAsync(TimeSpan.FromSeconds(5));
            if (continuous)
            {
                Runtime.SetOfflineTranslationEnabled(true);
                Assert.True(Runtime.TryStartBackgroundWork());
                return;
            }
            if (deferMonitor) return;
            StartMonitor();
        }
        public void StartMonitor()
        {
            var cancellation = (CancellationTokenSource)typeof(TranslationRuntime).GetField("_runtimeMissMonitorCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime)!;
            Set("_runtimeMissMonitorTask", (Task)typeof(TranslationRuntime).GetMethod("MonitorRuntimeMissesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Runtime, [cancellation.Token])!);
        }
        public Task Send(WirePage screen) => _writer!.WriteLineAsync(Json(screen));
        public Task SendLegacy(string text, int command) => _writer!.WriteLineAsync(JsonSerializer.Serialize(new
        { type = "capture", id = "legacy", kind = "dialogue", text, context = "", node_id = Row(text, command).location, branch_path = "www/data/Map001.json" }));
        public Task SendHud(string text) => _writer!.WriteLineAsync(JsonSerializer.Serialize(new
        { type = "capture", id = "hud", kind = "ui", text, context = "rpgm:runtime:ui:" + text,
            node_id = "rpgm:runtime:ui:" + text, branch_path = "" }));
        public Task WaitRequested(string text) => Until(() => Timeline().Any(line => line.Contains("request_received", StringComparison.Ordinal)
            && line.Contains(text, StringComparison.Ordinal)));
        public string GameRoot => _files.Directory;
        public long FocusGeneration => ((TranslationCoordinator)typeof(TranslationRuntime)
            .GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime)!).CurrentFocusGeneration;
        public async Task ReplaceConnection()
        {
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnState(BridgeConnectionState state) { if (state.Connected) connected.TrySetResult(); }
            _server.ConnectionStateObserved += OnState;
            try
            {
                _oldClients.Add(_client!); _oldWriters.Add(_writer!);
                _client = new("127.0.0.1", _port);
                _writer = new(_client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                await _writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":" + Environment.ProcessId + "}");
                await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { _server.ConnectionStateObserved -= OnState; }
        }
        public void WriteProgress(WirePage screen) => File.AppendAllText(Path.Combine(_data, "runtime-progress.tsv"), FileRow(screen) + "\n");
        public void WriteMiss(string kind, string text) => File.AppendAllText(Path.Combine(_data, "runtime-misses.tsv"),
            kind + "\t" + Encode(text) + "\trpgm:Map001.json:event/1/page/0/list/1:" + kind + "\n");
        public int MissInventoryCount => GameTextCatalogScanner.ReadRuntimeMisses(_files.Directory).Count;
        public bool MissBuffered(string text) => Timeline().Any(line => line.Contains("live_buffered", StringComparison.Ordinal)
            && line.Contains("runtime_miss_file", StringComparison.Ordinal) && line.Contains(text, StringComparison.Ordinal));
        public Task WaitMissBuffered(string text) => Until(() => MissBuffered(text));
        public bool IsLatest(string id, long revision) => ((TranslationRuntime.RuntimeRpgMakerScreenInbox)typeof(TranslationRuntime)
            .GetField("_rpgMakerScreens", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime)!).IsLatest(id, revision);
        public Task WaitLatest(string id, long revision) => Until(() => IsLatest(id, revision));
        public void Wake() => ((RuntimeProgressSignal)typeof(TranslationRuntime).GetField("_progressSignal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Runtime)!).Notify();
        public bool Cached(string text) => Cache.TryGet("en", "zh-CN", "dialogue", "", text, out _);
        public void Seed(string text) => Cache.Set("en", "zh-CN", "dialogue", "", text, "已有译文");
        public Task WaitCached(string text) => Until(() => Cached(text));
        public Task WaitEvent(string eventName) => Until(() => Timeline().Any(line => line.Contains("\"event\":\"" + eventName + "\"", StringComparison.Ordinal)));
        public Task WaitResolved(string text) => Until(() => Timeline().Any(line => line.Contains("progress_resolved", StringComparison.Ordinal)
            && line.Contains(text, StringComparison.Ordinal)));
        public Task WaitCaptured(string detail) => Until(() => Timeline().Any(line => line.Contains("capture_screen", StringComparison.Ordinal)
            && line.Contains(detail, StringComparison.Ordinal)));
        public async Task WaitPoll()
        {
            // The durable observation is a deterministic acknowledgement that
            // the late file row has been read and screened by this monitor.
            await Until(() => Timeline().Any(line => line.Contains("runtime_progress_file", StringComparison.Ordinal)
                && line.Contains("Story line 1", StringComparison.Ordinal)));
        }
        private string[] Timeline()
        { _timeline.Flush(); using var file = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var reader = new StreamReader(file); return reader.ReadToEnd().Split('\n'); }
        public void SaveTrace(string fileName)
        {
            var directory = Environment.GetEnvironmentVariable("EN_CN_LT_TEST_TRACE_DIRECTORY");
            if (string.IsNullOrEmpty(directory)) return;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, fileName), JsonSerializer.Serialize(Provider.Trace.ToArray(), new JsonSerializerOptions { WriteIndented = true }));
            _timeline.Flush();
            File.Copy(_timeline.Path, Path.Combine(directory, fileName + ".timeline.jsonl"), overwrite: true);
        }
        public async ValueTask DisposeAsync()
        {
            SaveTrace("last-fixture-" + Guid.NewGuid().ToString("N") + ".json");
            _client?.Dispose(); foreach (var client in _oldClients) client.Dispose();
            await Runtime.DisposeAsync(); _writer?.Dispose(); foreach (var writer in _oldWriters) writer.Dispose(); _files.Dispose();
        }
    }

    private sealed class ControlledProvider(string blocked) : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _cancelled = new();
        public ConcurrentQueue<object> Trace { get; } = new();
        public ConcurrentQueue<TranslationRequestItem> Items { get; } = new();
        private readonly ConcurrentQueue<string> _starts = new();
        public string[] Starts => _starts.ToArray();
        public string DisplayName => "Controlled RPGM memory provider";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1000000;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task WaitStarted(string text) => _started.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(8));
        public Task WaitCancelled(string text) => _cancelled.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(8));
        public bool HasCancelled(string text) => _cancelled.TryGetValue(text, out var cancelled) && cancelled.Task.IsCompleted;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) => TranslateStreamingAsync(items, settings, progress, null, cancellationToken);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted, CancellationToken cancellationToken)
        {
            foreach (var item in items)
            {
                Items.Enqueue(item);
                _starts.Enqueue(item.Text);
                Trace.Enqueue(new { phase = "submitted", item.Text, item.Kind, source = item.BranchPath, node = item.NodeId, sourceContext = item.GameContext });
                _started.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            }
            try
            {
                if (items.Any(item => item.Text == blocked)) await Release.Task.WaitAsync(cancellationToken);
                foreach (var item in items) { itemCompleted?.Invoke(new(item.Id, "译文 " + item.Text)); Trace.Enqueue(new { phase = "completed", item.Text }); }
                return new Dictionary<string, string>();
            }
            catch (OperationCanceledException)
            {
                foreach (var item in items)
                {
                    // Simulate a badly behaved provider with a late result;
                    // production cancellation must still reject its cache write.
                    itemCompleted?.Invoke(new(item.Id, "过时结果 " + item.Text));
                    Trace.Enqueue(new { phase = "cancelled", item.Text });
                    _cancelled.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                }
                throw;
            }
        }
    }
    private static async Task Until(Func<bool> condition)
    { using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8)); while (!condition()) await Task.Delay(10, limit.Token); }
    private sealed class Files : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "rpgm-screen-tests-" + Guid.NewGuid().ToString("N"));
        public Files() => System.IO.Directory.CreateDirectory(Directory);
        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
