using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RoutePredictionProtocolTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static BridgeRuntimeTextObservation Anchor(string id = "occurrence-1", string connection = "connection-1") =>
        new(id, "dialogue", "Raw [name]\r\ntext", "scene-context", "game/story.rpy:12",
            "game/story.rpy:12", "current", IsRouteAnchor: true, ConnectionId: connection);

    private static Dictionary<string, object?> Envelope(BridgeRuntimeTextObservation anchor,
        object? entries = null) => new()
    {
        ["type"] = "prediction", ["version"] = 1,
        ["anchorId"] = anchor.MessageId, ["anchorKind"] = anchor.Kind,
        ["anchorText"] = anchor.Text, ["anchorContext"] = anchor.Context,
        ["anchorLocation"] = anchor.Location,
        ["entries"] = entries ?? new[] { new RoutePredictionEntry("dialogue", "Next line") },
        ["truncated"] = false, ["reason"] = "bounded_next",
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonOptions);

    [Fact]
    public void ValidOrderedEntriesAllowOptionalNullsAndDeduplicateGlobalNames()
    {
        var anchor = Anchor();
        var items = new[]
        {
            new RoutePredictionEntry("dialogue", "First", Context: null, NodeId: null),
            new RoutePredictionEntry("name", "Anna", "scene-a"),
            new RoutePredictionEntry("name", "Anna", "scene-b"),
            new RoutePredictionEntry("dialogue", "Second", "scene-b"),
        };
        Assert.True(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, items)), anchor, out var prediction));
        Assert.Same(anchor, prediction.Anchor);
        Assert.Equal(new[] { "First", "Anna", "Second" }, prediction.Entries.Select(item => item.Text));
        Assert.Null(prediction.Entries[0].Context);
    }

    [Fact]
    public void ParserRequiresMarkedValidAnchorAndExactRawIdentity()
    {
        var anchor = Anchor();
        foreach (var pair in new Dictionary<string, object?>
        {
            ["anchorId"] = "previous-occurrence", ["anchorKind"] = "menu",
            ["anchorText"] = anchor.Text.Replace("\r\n", "\n"),
            ["anchorContext"] = "scene-context ", ["anchorLocation"] = "game/story.rpy:13",
        })
        {
            var envelope = Envelope(anchor);
            envelope[pair.Key] = pair.Value;
            Assert.False(RoutePredictionProtocol.TryParse(Json(envelope), anchor, out _));
        }
        Assert.False(RoutePredictionProtocol.TryParse(null, anchor, out _));
        Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor)), null, out _));
        Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor)), anchor with { IsRouteAnchor = false }, out _));
        foreach (var id in new[] { "", " ", new string('x', 257), "bad\0id", null! })
        {
            var malformed = anchor with { MessageId = id };
            Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(malformed)), malformed, out _));
        }
    }

    [Fact]
    public void EmptyPredictionIsAnExplicitBarrierAndDoesNotExpireLikeAMissingPrediction()
    {
        var anchor = Anchor();
        var envelope = Envelope(anchor, Array.Empty<RoutePredictionEntry>());
        envelope["reason"] = "menu_barrier";
        Assert.True(RoutePredictionProtocol.TryParse(Json(envelope), anchor, out var prediction));
        Assert.Empty(prediction.Entries);
        var inbox = new RuntimeRoutePredictionInbox();
        var now = DateTimeOffset.UtcNow;
        var screen = new[] { new TranslationRuntime.RuntimeProgressEntry(anchor.Kind, anchor.Text, anchor.Context, anchor.Location) };
        inbox.ObserveAnchor(anchor, now);
        Assert.Null(inbox.Match(screen, now.AddSeconds(2)));
        Assert.True(inbox.Offer(prediction));
        var retained = inbox.Match(screen, now.AddMinutes(1));
        Assert.NotNull(retained);
        Assert.Same(prediction, retained!.Prediction);
        Assert.False(inbox.Offer(prediction));
    }

    [Fact]
    public void PendingCaptureGuardEndsOnlyWhenTheExactOccurrenceIsDrained()
    {
        var inbox = new RuntimeRoutePredictionInbox();
        var now = DateTimeOffset.UtcNow;
        var anchor = Anchor("first");
        var firstRevision = inbox.ObservePendingAnchor(anchor, now);
        var next = anchor with { MessageId = "same-text-new-occurrence" };
        var nextRevision = inbox.ObservePendingAnchor(next, now);
        var prediction = new BridgeRoutePrediction(next, [], false, "menu_barrier");
        Assert.True(inbox.Offer(prediction));
        var staleScreen = new[] { new TranslationRuntime.RuntimeProgressEntry("dialogue", "Previous", "", "") };
        inbox.CompleteCapture(firstRevision);
        Assert.Null(inbox.Match(staleScreen, now, out var stillPending));
        Assert.True(stillPending);
        inbox.CompleteCapture(nextRevision);
        Assert.Null(inbox.Match(staleScreen, now, out var drained));
        Assert.False(drained);
        var currentScreen = new[] { new TranslationRuntime.RuntimeProgressEntry(next.Kind, next.Text, next.Context, next.Location) };
        Assert.Same(prediction, inbox.Match(currentScreen, now, out var currentPending)!.Prediction);
        Assert.False(currentPending);
    }

    [Fact]
    public void PendingCaptureGuardExpiresEvenWhenItsPredictionHasArrived()
    {
        var inbox = new RuntimeRoutePredictionInbox();
        var now = DateTimeOffset.UtcNow;
        var anchor = Anchor();
        inbox.ObservePendingAnchor(anchor, now);
        Assert.True(inbox.Offer(new(anchor, [], false, "menu_barrier")));
        var staleScreen = new[] { new TranslationRuntime.RuntimeProgressEntry("dialogue", "Previous", "", "") };
        Assert.Null(inbox.Match(staleScreen, now, out var pending));
        Assert.True(pending);
        Assert.Null(inbox.Match(staleScreen, now.AddSeconds(2), out var expired));
        Assert.False(expired);
        var currentScreen = new[] { new TranslationRuntime.RuntimeProgressEntry(anchor.Kind, anchor.Text, anchor.Context, anchor.Location) };
        Assert.NotNull(inbox.Match(currentScreen, now.AddSeconds(2), out _));
    }

    [Fact]
    public void ACurrentCaptureWithoutPredictionStillUsesTheExistingOneSecondTimeout()
    {
        var inbox = new RuntimeRoutePredictionInbox();
        var now = DateTimeOffset.UtcNow;
        var anchor = Anchor();
        inbox.ObservePendingAnchor(anchor, now);
        var currentScreen = new[] { new TranslationRuntime.RuntimeProgressEntry(anchor.Kind, anchor.Text, anchor.Context, anchor.Location) };
        Assert.NotNull(inbox.Match(currentScreen, now, out var pending));
        Assert.False(pending);
        Assert.Null(inbox.Match(currentScreen, now.AddSeconds(2), out var expired));
        Assert.False(expired);
    }

    [Fact]
    public void CancelledOrDrainedButOverriddenCapturesCannotKeepAStaleScreenGuard()
    {
        var inbox = new RuntimeRoutePredictionInbox();
        var now = DateTimeOffset.UtcNow;
        var anchor = Anchor();
        var staleScreen = new[] { new TranslationRuntime.RuntimeProgressEntry("dialogue", "Durable screen", "", "") };
        var revision = inbox.ObservePendingAnchor(anchor, now);
        Assert.Null(inbox.Match(staleScreen, now, out var pending));
        Assert.True(pending);
        // Drain acknowledges the raw socket occurrence before file/screen
        // selection; even a subsequently overridden row must end the guard.
        inbox.CompleteCapture(revision);
        Assert.Null(inbox.Match(staleScreen, now, out var drained));
        Assert.False(drained);
        inbox.ObservePendingAnchor(anchor, now);
        inbox.CancelPendingCapture();
        Assert.Null(inbox.Match(staleScreen, now, out var disconnected));
        Assert.False(disconnected);
    }

    [Fact]
    public void EntryAndUtf8ByteBudgetsApplyBeforeDeduplication()
    {
        var anchor = Anchor();
        var boundary = Enumerable.Range(0, RoutePredictionProtocol.MaximumEntries).Select(i => new RoutePredictionEntry("ui", "Line " + i)).ToArray();
        Assert.True(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, boundary)), anchor, out _));
        var oversized = Enumerable.Repeat(new RoutePredictionEntry("ui", "Same"), RoutePredictionProtocol.MaximumEntries + 1).ToArray();
        Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, oversized)), anchor, out _));
        var withinBytes = Json(Envelope(anchor, new[] { new RoutePredictionEntry("dialogue", new string('界', 18_000)) }));
        var overBytes = Json(Envelope(anchor, new[] { new RoutePredictionEntry("dialogue", new string('界', 21_000)) }));
        Assert.True(Encoding.UTF8.GetByteCount(withinBytes) < RoutePredictionProtocol.MaximumBytes);
        Assert.True(Encoding.UTF8.GetByteCount(overBytes) > RoutePredictionProtocol.MaximumBytes);
        Assert.True(RoutePredictionProtocol.TryParse(withinBytes, anchor, out _));
        Assert.False(RoutePredictionProtocol.TryParse(overBytes, anchor, out _));
    }

    [Fact]
    public void CandidateConfidenceIsValidatedAndCappedIndependently()
    {
        var anchor = Anchor();
        var entries = Enumerable.Range(0, 6).Select(i => new RoutePredictionEntry("dialogue", "Candidate " + i, Confidence: "candidate")).ToArray();
        Assert.True(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, entries)), anchor, out _));
        Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, entries.Append(entries[0]).ToArray())), anchor, out _));
        Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, new[] { entries[0] with { Confidence = "guaranteed" } })), anchor, out _));
        Assert.True(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, new[] { new { kind = "dialogue", text = "Old bridge" } })), anchor, out var old));
        Assert.Equal("static", old.Entries[0].Confidence);
    }

    [Fact]
    public void RequiredEntryFieldsAndMetadataBoundsRejectMalformedValues()
    {
        var anchor = Anchor();
        foreach (var bad in new object?[] { null, new { kind = "script", text = "Code" },
                     new { kind = "ui", text = (string?)null }, new { kind = "ui", text = " " },
                     new { kind = "ui", text = "bad\0text" } })
            Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, new[] { bad })), anchor, out _));
        foreach (var field in new Dictionary<string, int>
        {
            ["context"] = 2048, ["node_id"] = 256, ["branch_path"] = 256,
            ["speaker_key"] = 128, ["speaker_display"] = 256,
        })
        {
            var entry = new Dictionary<string, object?> { ["kind"] = "ui", ["text"] = "Good", [field.Key] = new string('x', field.Value) };
            Assert.True(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, new[] { entry })), anchor, out _));
            entry[field.Key] = new string('x', field.Value + 1);
            Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, new[] { entry })), anchor, out _));
            entry[field.Key] = "bad\0metadata";
            Assert.False(RoutePredictionProtocol.TryParse(Json(Envelope(anchor, new[] { entry })), anchor, out _));
        }
    }

    [Fact]
    public void MalformedEnvelopeTypesAndNullDtoFieldsFailClosed()
    {
        var anchor = Anchor();
        foreach (var value in new[] { "null", "[]", "{broken", "\"text\"" })
            Assert.False(RoutePredictionProtocol.TryParse(value, anchor, out _));
        foreach (var pair in new Dictionary<string, object?>
        {
            ["version"] = "1", ["entries"] = null, ["anchorText"] = null,
            ["truncated"] = null, ["reason"] = new string('x', 129),
        })
        {
            var envelope = Envelope(anchor);
            envelope[pair.Key] = pair.Value;
            Assert.False(RoutePredictionProtocol.TryParse(Json(envelope), anchor, out _));
        }
        var supportedNull = Envelope(anchor);
        supportedNull["reason"] = null;
        Assert.True(RoutePredictionProtocol.TryParse(Json(supportedNull), anchor, out var prediction));
        Assert.Equal("", prediction.Reason);
    }

    [Fact]
    public async Task ServerRequiresAnExplicitRouteAnchorOnTheSameConnection()
    {
        await using var harness = new ServerHarness();
        using var peer = await harness.ConnectAsync();
        var anchor = Anchor();
        await peer.SendAsync(Envelope(anchor));
        await peer.SendCaptureAsync(anchor with { IsRouteAnchor = false });
        await peer.SendAsync(Envelope(anchor));
        await peer.BarrierAsync();
        Assert.Empty(harness.Predictions);
        await peer.SendCaptureAsync(anchor);
        await peer.SendAsync(Envelope(anchor));
        await peer.BarrierAsync();
        Assert.Single(harness.Predictions);
        Assert.Equal(anchor.MessageId, harness.Predictions.Single().Anchor.MessageId);
    }

    [Fact]
    public async Task RepeatedSentenceWithANewCaptureIdRejectsPreviousPrediction()
    {
        await using var harness = new ServerHarness();
        using var peer = await harness.ConnectAsync();
        var old = Anchor("old");
        var current = Anchor("new");
        await peer.SendCaptureAsync(old);
        await peer.SendCaptureAsync(current);
        await peer.SendAsync(Envelope(old));
        await peer.SendAsync(Envelope(current));
        await peer.BarrierAsync();
        Assert.Equal("new", Assert.Single(harness.Predictions).Anchor.MessageId);
    }

    [Fact]
    public async Task HeartbeatsAndUiCapturesDoNotReplaceTheRouteAnchor()
    {
        await using var harness = new ServerHarness();
        using var peer = await harness.ConnectAsync();
        var anchor = Anchor();
        await peer.SendCaptureAsync(anchor);
        await peer.SendCaptureAsync(anchor with { MessageId = "heartbeat", IsRouteAnchor = false });
        await peer.SendCaptureAsync(anchor with { MessageId = "ui", Kind = "ui", IsRouteAnchor = true });
        await peer.SendAsync(Envelope(anchor));
        await peer.BarrierAsync();
        Assert.Equal(anchor.MessageId, Assert.Single(harness.Predictions).Anchor.MessageId);
        Assert.Single(harness.Observations.Where(item => item.IsRouteAnchor));
    }

    [Fact]
    public async Task CrossConnectionIdReuseCannotAttachOldPredictionsToANewRoute()
    {
        await using var harness = new ServerHarness();
        using var oldPeer = await harness.ConnectAsync();
        using var newPeer = await harness.ConnectAsync();
        var anchor = Anchor("same-id");
        await oldPeer.SendCaptureAsync(anchor);
        await oldPeer.BarrierAsync();
        await newPeer.SendAsync(Envelope(anchor));
        await newPeer.BarrierAsync();
        Assert.Empty(harness.Predictions);
        await newPeer.SendCaptureAsync(anchor);
        await newPeer.BarrierAsync();
        await oldPeer.SendAsync(Envelope(anchor));
        await oldPeer.BarrierAsync();
        Assert.Empty(harness.AcceptedPredictions);
        await newPeer.SendAsync(Envelope(anchor));
        await newPeer.BarrierAsync();
        var accepted = Assert.Single(harness.AcceptedPredictions);
        Assert.Equal(harness.Observations.Last().ConnectionId, accepted.Anchor.ConnectionId);
        Assert.NotEqual(harness.Observations.First().ConnectionId, accepted.Anchor.ConnectionId);
    }

    [Fact]
    public async Task MalformedCaptureIdentifiersCannotCreateRouteAnchors()
    {
        await using var harness = new ServerHarness();
        using var peer = await harness.ConnectAsync();
        foreach (var id in new[] { "", " ", new string('x', 257), "bad\0id", null! })
        {
            var anchor = Anchor(id);
            await peer.SendCaptureAsync(anchor);
            await peer.SendAsync(Envelope(anchor));
        }
        await peer.BarrierAsync();
        Assert.DoesNotContain(harness.Observations, item => item.IsRouteAnchor);
        Assert.Empty(harness.Predictions);
    }

    [Fact]
    public async Task ProgressSignalCoalescesAndDoesNotLoseWakeupsAfterOtherWorkWins()
    {
        var signal = new RuntimeProgressSignal();
        var waiting = signal.WaitTask;
        for (var i = 0; i < 256; i++)
        {
            // Repeated completed provider work must not create a new signal
            // waiter or consume the next progress notification.
            var provider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var race = Task.WhenAny(waiting, provider.Task);
            provider.SetResult();
            Assert.Same(provider.Task, await race);
            Assert.Same(waiting, signal.WaitTask);
            signal.BeginDrain();
            Assert.Same(waiting, signal.WaitTask);
        }
        Parallel.For(0, 256, _ => signal.Notify());
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(waiting, signal.WaitTask);
        signal.BeginDrain();
        var next = signal.WaitTask;
        Assert.NotSame(waiting, next);
        Assert.False(next.IsCompleted);
        await Task.Run(signal.Notify);
        await next.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedImmediateShutdownReleasesListeningAndConnectedSockets(bool connect)
    {
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var harness = new ServerHarness();
            Peer? peer = null;
            try
            {
                if (connect) peer = await harness.ConnectAsync();
                if ((iteration & 1) != 0) await Task.Yield();
                await harness.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { peer?.Dispose(); }
        }
    }

    private sealed class ServerHarness : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "route-protocol-" + Guid.NewGuid().ToString("N"));
        private readonly TranslationCoordinator _coordinator;
        private readonly BridgeServer _server;
        private readonly RuntimeRoutePredictionInbox _inbox = new();
        private readonly int _port;
        public ConcurrentQueue<BridgeRuntimeTextObservation> Observations { get; } = new();
        public ConcurrentQueue<BridgeRoutePrediction> Predictions { get; } = new();
        public ConcurrentQueue<BridgeRoutePrediction> AcceptedPredictions { get; } = new();

        public ServerHarness()
        {
            Directory.CreateDirectory(_directory);
            _coordinator = new(new TranslationCache(Path.Combine(_directory, "cache.json")),
                new NoTranslationProvider(), new AppSettings { PrimaryTranslationEngine = "test",  WorkerParallelism = 1 });
            _server = new(_coordinator);
            _server.RuntimeTextObserved += item =>
            {
                Observations.Enqueue(item);
                _inbox.ObserveAnchor(item, DateTimeOffset.UtcNow);
            };
            _server.RoutePredictionObserved += item =>
            {
                Predictions.Enqueue(item);
                if (_inbox.Offer(item)) AcceptedPredictions.Enqueue(item);
            };
            _port = _server.Start();
        }

        public async Task<Peer> ConnectAsync()
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, _port);
            return new Peer(client);
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            await _coordinator.DisposeAsync();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class Peer(TcpClient client) : IDisposable
    {
        private readonly StreamWriter _writer = new(client.GetStream(), new UTF8Encoding(false), leaveOpen: true)
        { AutoFlush = true, NewLine = "\n" };
        private readonly StreamReader _reader = new(client.GetStream(), Encoding.UTF8, leaveOpen: true);

        public Task SendAsync(object value) => _writer.WriteLineAsync(Json(value));

        public Task SendCaptureAsync(BridgeRuntimeTextObservation anchor) => SendAsync(new
        {
            type = "capture", id = anchor.MessageId, kind = anchor.Kind, text = anchor.Text,
            context = anchor.Context, node_id = anchor.NodeId, branch_path = anchor.BranchPath,
            route_anchor = anchor.IsRouteAnchor,
        });

        public async Task BarrierAsync()
        {
            await SendAsync(new { type = "bridge_hello", pid = 123 });
            var response = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("bridge_reset", response);
        }

        public void Dispose()
        {
            _writer.Dispose();
            _reader.Dispose();
            client.Dispose();
        }
    }

    private sealed class NoTranslationProvider : ITranslationProvider
    {
        public string DisplayName => "offline route protocol test";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Capture/prediction messages must not call a translator in this harness.");
    }
}
