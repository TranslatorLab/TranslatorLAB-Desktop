using System.Net;
using System.Net.Sockets;
using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class BridgeReadinessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bridge-readiness-" + Guid.NewGuid().ToString("N"));
    private string Diagnostic => Path.Combine(_root, "rpgmaker-bridge-startup-error.log");

    [Fact]
    public async Task BackgroundLoopsSurviveDisconnectionBeforeUiTakesOwnership()
    {
        Directory.CreateDirectory(_root);
        var settings = new AppSettings { PrimaryTranslationEngine = "test",  SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
        var cache = new TranslationCache(Path.Combine(_root, "cache.json"), repairRpgMakerText: true);
        var provider = new RecordingProvider();
        var coordinator = new TranslationCoordinator(cache, provider, settings, minimumRequestInterval: TimeSpan.Zero);
        var server = new BridgeServer(coordinator);
        var timeline = new TranslationTimeline(Path.Combine(_root, "timeline.jsonl"));
        var logPath = Path.Combine(_root, "debug.log");
        var log = new StreamWriter(logPath);
        var game = new GameInfo(GameEngineKind.RpgMakerMv, Environment.ProcessPath!, _root, _root, "synthetic");
        await using var runtime = (TranslationRuntime)Activator.CreateInstance(typeof(TranslationRuntime),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [coordinator, server, timeline, log, logPath, _root, game, cache, settings], null)!;
        typeof(TranslationRuntime).GetField("_catalogEntries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(runtime, new[] { new CatalogEntry("dialogue", "A synthetic greeting.", "", "data/Map001.json", "event1") });
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Loop ownership/catalog discovery is independent from admission while
        // the bridge is disconnected; do not couple it to localized status copy.
        runtime.StatusChanged += _ => { if (runtime.ActivitySnapshot.Progress.IsCatalogInitialized) queued.TrySetResult(); };
        var port = server.Start();
        Assert.True(runtime.WaitingForBridge);
        Assert.True(runtime.TryStartBackgroundWork());
        Assert.False(runtime.TryStartBackgroundWork());
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(provider.Requested.Task.IsCompleted);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":" + Environment.ProcessId + "}");
        await provider.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(runtime.WaitingForBridge);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task ConnectionRequiresValidatedHelloAndClearsOnDisconnect()
    {
        Directory.CreateDirectory(_root);
        await using var coordinator = new TranslationCoordinator(new TranslationCache(Path.Combine(_root, "cache.json")),
            new UnusedProvider(), new AppSettings { PrimaryTranslationEngine = "test",  SourceLanguage = "en", TargetLanguage = "zh-CN" });
        await using var server = new BridgeServer(coordinator) { ValidateBridgeProcess = pid => pid == 42 };
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.DebugMessage += message => { if (message.Contains("未通过")) rejected.TrySetResult(); };
        server.StatusChanged += message => { if (message.Contains("已断开")) disconnected.TrySetResult(); };
        var port = server.Start();
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            Assert.False(server.HasReadyBridge);
            await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":1}");
            await rejected.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(server.HasReadyBridge);
            Assert.False(server.FirstReady.IsCompleted);
            await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":42}");
            Assert.Contains("bridge_reset", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            await server.FirstReady.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(server.HasReadyBridge);
            // Duplicate hello must not leak a connection reference count.
            await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":42}");
            Assert.Contains("bridge_reset", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
        }
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(server.HasReadyBridge);
    }

    [Fact]
    public async Task WaitingStopsOnCancellationWithoutKillingAnything()
    {
        using var cancellation = new CancellationTokenSource();
        var task = Wait(() => false, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task TimeoutIsExplicitAndDoesNotPretendToTranslate()
    {
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => Wait(() => false, timeout: TimeSpan.FromMilliseconds(15)));
        Assert.Contains("后台翻译尚未开始", exception.Message);
    }

    [Fact]
    public async Task HandshakeWakesImmediatelyAndGameExitFails()
    {
        await Wait(() => true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => BridgeStartupMonitor.WaitAsync(
            () => false, new TaskCompletionSource().Task, () => true, Diagnostic,
            DateTime.UtcNow, TimeSpan.FromMinutes(1), CancellationToken.None));
    }

    [Fact]
    public async Task FreshDiagnosticFailsWithSafeActionableMessage()
    {
        Directory.CreateDirectory(_root);
        var started = DateTime.UtcNow.AddSeconds(-1);
        File.WriteAllText(Diagnostic, "{\"code\":\"path_invalid\",\"message\":\"do not surface untrusted content\"}");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => BridgeStartupMonitor.WaitAsync(
            () => false, new TaskCompletionSource().Task, () => false, Diagnostic,
            started, TimeSpan.FromMinutes(1), CancellationToken.None));
        Assert.Contains("data/js", exception.Message);
        Assert.DoesNotContain("untrusted", exception.Message);
    }

    [Fact]
    public void OldPartialAndUnknownDiagnosticsAreIgnored()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Diagnostic, "{\"code\":\"init_failed\"}");
        Assert.Null(BridgeStartupMonitor.ReadCurrentDiagnostic(Diagnostic, DateTime.UtcNow.AddMinutes(1)));
        File.WriteAllText(Diagnostic, "{");
        Assert.Null(BridgeStartupMonitor.ReadCurrentDiagnostic(Diagnostic, DateTime.UtcNow.AddMinutes(-1)));
        File.WriteAllText(Diagnostic, "{\"code\":\"unknown\"}");
        Assert.Null(BridgeStartupMonitor.ReadCurrentDiagnostic(Diagnostic, DateTime.UtcNow.AddMinutes(-1)));
    }

    private Task Wait(Func<bool> ready, CancellationToken cancellation = default, TimeSpan? timeout = null) =>
        BridgeStartupMonitor.WaitAsync(ready, new TaskCompletionSource().Task, () => false, Diagnostic,
            DateTime.UtcNow, timeout ?? TimeSpan.FromSeconds(5), cancellation);

    private sealed class UnusedProvider : ITranslationProvider
    {
        public string DisplayName => "No API in handshake test";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Handshake must not request translation.");
    }

    private sealed class RecordingProvider : ITranslationProvider
    {
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public string DisplayName => "Synthetic resume test";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Requested.TrySetResult();
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => "合成问候。"));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
