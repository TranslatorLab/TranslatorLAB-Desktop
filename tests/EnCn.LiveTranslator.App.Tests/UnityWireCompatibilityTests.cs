using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.UnityPlugin;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class UnityWireCompatibilityTests
{
    [Fact]
    public void ActualPluginPredictionJsonMatchesControllerAndContinuationProtocol()
    {
        var anchor = new BridgeRuntimeTextObservation("resonance-1", "dialogue", "Current line.",
            "Resonance.Dialogue:intro", "resonance:intro:1", "resonance:intro:1", "resonance:intro", true, "connection");
        var message = new WireMessage { Type = "prediction", Version = 1, AnchorId = anchor.MessageId,
            AnchorKind = anchor.Kind, AnchorText = anchor.Text, AnchorContext = anchor.Context, AnchorLocation = anchor.Location,
            Cursor = "cursor", Entries = new List<WireRouteEntry> { new() { Kind = "dialogue", Text = "Next line.",
                Context = anchor.Context, NodeId = "resonance:intro:2", BranchPath = anchor.BranchPath,
                SpeakerKey = "hero", SpeakerDisplay = "Hero", Confidence = "static" } } };
        Assert.True(RoutePredictionProtocol.TryParse(Encoding.UTF8.GetString(JsonCodec.Serialize(message)), anchor, out var first));
        Assert.Equal(0, first.Page); Assert.Equal("Next line.", Assert.Single(first.Entries).Text);
        var inbox = new RuntimeRoutePredictionInbox(); var now = DateTimeOffset.UtcNow;
        inbox.ObserveAnchor(anchor, now); Assert.True(inbox.Offer(first));
        Assert.True(inbox.TryContinue(first, now, out var request));
        var incoming = JsonCodec.Deserialize(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        { type = "prediction_continue", version = 1, anchorId = request.Anchor.MessageId, cursor = request.Cursor, id = request.Id })));
        Assert.Equal(request.Id, incoming.Id); Assert.Equal(anchor.MessageId, incoming.AnchorId);
        message.Page = request.Page; message.RequestId = request.Id;
        Assert.True(RoutePredictionProtocol.TryParse(Encoding.UTF8.GetString(JsonCodec.Serialize(message)), anchor, out var next));
        Assert.True(inbox.Offer(next));
        var stale = anchor with { MessageId = "resonance-2" };
        Assert.False(RoutePredictionProtocol.TryParse(Encoding.UTF8.GetString(JsonCodec.Serialize(message)), stale, out _));
    }

    [Fact]
    public void TranslationResponseKeepsOriginalContextAndText()
    {
        var message = JsonCodec.Deserialize(Encoding.UTF8.GetBytes("{\"type\":\"translation\",\"id\":\"line-1\",\"kind\":\"dialogue\",\"text\":\"How are you?\",\"context\":\"Resonance.Dialogue:intro\",\"translation\":\"你好吗？\"}"));
        Assert.Equal("How are you?", message.Text); Assert.Equal("你好吗？", message.Translation);
        Assert.Equal("Resonance.Dialogue:intro", message.Context);
    }

    [Fact]
    public async Task PluginHelloAndExplicitSkipFalseAreAcceptedByActualController()
    {
        var root = Path.Combine(Path.GetTempPath(), "unity-wire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var coordinator = new TranslationCoordinator(new TranslationCache(Path.Combine(root, "cache.json")),
                new NoModelProvider(), new AppSettings { PrimaryTranslationEngine = "test" });
            await using var server = new BridgeServer(coordinator) { ValidateBridgeProcess = pid => pid == Environment.ProcessId };
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var states = new List<bool>();
            server.PlaybackStateObserved += state => { states.Add(state.IsSkipping); if (!state.IsSkipping) finished.TrySetResult(); };
            using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, server.Start());
            using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(Encoding.UTF8.GetString(JsonCodec.Serialize(new WireMessage
            { Type = "bridge_hello", ProcessId = Environment.ProcessId })));
            Assert.Contains("bridge_reset", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            foreach (var skipping in new[] { true, false })
                await writer.WriteLineAsync(Encoding.UTF8.GetString(JsonCodec.Serialize(new WireMessage
                { Type = "playback_state", Version = 1, IsSkipping = skipping })));
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { true, false }, states); Assert.True(server.HasReadyBridge);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class NoModelProvider : ITranslationProvider
    {
        public string DisplayName => "No inference in protocol test";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Metadata must not start a model.");
    }
}
