using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class BridgePlaybackProtocolTests
{
    [Fact]
    public async Task PlaybackMetadataRequiresValidatedHelloAndNeverBecomesTranslatableText()
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "work", "playback-protocol-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var provider = new NeverCalledProvider();
            await using var coordinator = new TranslationCoordinator(new TranslationCache(Path.Combine(root, "cache.json")), provider,
                new AppSettings { PrimaryTranslationEngine = "test",  SourceLanguage = "en", TargetLanguage = "zh-CN" });
            await using var server = new BridgeServer(coordinator) { ValidateBridgeProcess = pid => pid == 42 };
            var states = new List<BridgePlaybackState>();
            var debug = new List<string>();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.DebugMessage += message => debug.Add(message);
            server.PlaybackStateObserved += state => { states.Add(state); if (!state.IsSkipping) completed.TrySetResult(); };
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Start());
            using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync("{\"type\":\"playback_state\",\"version\":1,\"skipping\":false}");
            await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":42}");
            Assert.Contains("bridge_reset", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            await writer.WriteLineAsync("{\"type\":\"playback_state\",\"version\":2,\"skipping\":false}");
            await writer.WriteLineAsync("{\"type\":\"playback_state\",\"version\":1}");
            await writer.WriteLineAsync("{\"type\":\"playback_state\",\"version\":1,\"skipping\":\"true\"}");
            await writer.WriteLineAsync("{\"type\":\"playback_state\",\"version\":1,\"skipping\":true}");
            await writer.WriteLineAsync("{\"type\":\"playback_state\",\"version\":1,\"skipping\":false}");
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { true, false }, states.Select(state => state.IsSkipping));
            Assert.All(states, state => Assert.False(string.IsNullOrWhiteSpace(state.ConnectionId)));
            Assert.Equal(0, provider.Calls);
            Assert.DoesNotContain(debug, value => value.Contains("playback_state", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed class NeverCalledProvider : ITranslationProvider
    {
        internal int Calls;
        public string DisplayName => "Offline never called";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        { Calls++; throw new InvalidOperationException("Playback state is metadata, not text."); }
    }
}
