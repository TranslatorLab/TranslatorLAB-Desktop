using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class BridgeNativeLanguageProtocolTests
{
    [Fact]
    public async Task ValidatedLanguageStateIsMetadataAndMalformedOrUnverifiedStatesAreIgnored()
    {
        var root = Path.Combine(Path.GetTempPath(), "translator-language-protocol", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var provider = new NeverCalledProvider();
            await using var coordinator = new TranslationCoordinator(new TranslationCache(Path.Combine(root, "cache.json")), provider, new AppSettings { PrimaryTranslationEngine = "test" });
            await using var server = new BridgeServer(coordinator) { ValidateBridgeProcess = pid => pid == 42 };
            var states = new List<BridgeNativeLanguageState>();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.NativeLanguageStateObserved += state => { states.Add(state); if (state.Active) completed.TrySetResult(); };
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Start());
            using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
            const string paused = "{\"type\":\"native_language_state\",\"version\":1,\"active\":false,\"language\":\"\",\"expected_language\":\"live_translator_schinese\"}";
            await writer.WriteLineAsync(paused); // no handshake
            await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":42}");
            Assert.Contains("bridge_reset", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            await writer.WriteLineAsync(paused.Replace("\"version\":1", "\"version\":2"));
            await writer.WriteLineAsync(paused.Replace("\"active\":false", "\"active\":true")); // inconsistent
            await writer.WriteLineAsync(paused.Replace("\"expected_language\":\"live_translator_schinese\"", "\"expected_language\":null"));
            await writer.WriteLineAsync(paused);
            await writer.WriteLineAsync("{\"type\":\"native_language_state\",\"version\":1,\"active\":true,\"language\":\"live_translator_schinese\",\"expected_language\":\"live_translator_schinese\"}");
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { false, true }, states.Select(state => state.Active));
            Assert.All(states, state => Assert.False(string.IsNullOrEmpty(state.ConnectionId)));
            Assert.Equal(0, provider.Calls);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class NeverCalledProvider : ITranslationProvider
    {
        internal int Calls;
        public string DisplayName => "No translation expected";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        { Calls++; throw new InvalidOperationException("Language state must not be translated."); }
    }
}
