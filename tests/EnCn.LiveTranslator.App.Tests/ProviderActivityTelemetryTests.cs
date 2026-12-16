using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ProviderActivityTelemetryTests
{
    

    

    

    

    [Fact]
    public async Task LegacyProviderWithoutProgressStillHasAnAccurateInvocationLifecycle()
    {
        using var directory = new TestDirectory();
        var provider = new ProbeProvider("Offline legacy provider", blocked: true, report: false);
        await using var coordinator = CreateCoordinator(directory, provider);
        var request = Live(coordinator, "An ordinary legacy provider sentence.");
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, coordinator.ActivitySnapshot.ActiveProviderRequests);
        provider.Release.TrySetResult();
        Assert.NotNull(await request.WaitAsync(TimeSpan.FromSeconds(5)));
        await Until(() => coordinator.ActivitySnapshot.PendingRequests == 0);
        Assert.Equal(0, coordinator.ActivitySnapshot.ActiveProviderRequests);
    }

    

    

    

    

    [Fact]
    public async Task CachedKnownCatalogCompletesWithoutAProviderCall()
    {
        using var directory = new TestDirectory();
        var provider = new ProbeProvider("Offline final");
        await using var fixture = new RuntimeFixture(directory, provider);
        fixture.Cache.Publish("en", "zh-CN", "dialogue", "", "A cached catalog sentence.", "缓存译文",
            TranslationResultQuality.CodexFinal, replaceEqualQuality: true);
        await fixture.RunCatalog([new("dialogue", "A cached catalog sentence.", "", "game/story.rpy", "line:1")]);
        var snapshot = fixture.Runtime.ActivitySnapshot;
        Assert.True(snapshot.KnownCatalogCompleted);
        Assert.Equal(1, snapshot.Catalog.Cached);
        Assert.Equal(0, snapshot.ActiveProviderRequests);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task EmptyOrCancelledCatalogDoesNotClaimCompletion()
    {
        using var directory = new TestDirectory();
        await using var fixture = new RuntimeFixture(directory, new ProbeProvider("Offline final"));
        await fixture.RunCatalog([]);
        Assert.True(fixture.Runtime.ActivitySnapshot.Catalog.Processed);
        Assert.False(fixture.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        await fixture.RunCatalog([new("dialogue", "Not processed.", "", "game/story.rpy", "line:1")], new CancellationToken(true));
        Assert.True(fixture.Runtime.ActivitySnapshot.Catalog.WasCancelled);
        Assert.False(fixture.Runtime.ActivitySnapshot.KnownCatalogCompleted);
    }

    [Fact]
    public void FinalResultProgressIsNotConfusedWithActualBranchRetirement()
    {
        var tracker = new TranslationServiceActivityTracker();
        tracker.Update(1, "Codex CLI", new(TranslationRequestStage.Completed, "parsed", DateTimeOffset.UtcNow, 1));
        Assert.Equal(1, Assert.Single(tracker.Snapshot()).ActiveRequests);
        tracker.Update(1, "Codex CLI", new(TranslationRequestStage.BranchCompleted, "returned", DateTimeOffset.UtcNow, 1));
        Assert.Empty(tracker.Snapshot());
        tracker.Update(2, "Microsoft Translator", new(TranslationRequestStage.BranchStarted, "local", DateTimeOffset.UtcNow, 1));
        tracker.Update(2, "Codex CLI", new(TranslationRequestStage.WaitingForCapacity, "queued", DateTimeOffset.UtcNow, 1));
        tracker.FinishAttempt(2);
        Assert.Empty(tracker.Snapshot());
    }

    [Fact]
    public async Task ReaderPreservesNewPhaseIdentityAndUsefulTitles()
    {
        using var directory = new TestDirectory();
        var path = directory.File("timeline.jsonl");
        using (var timeline = new TranslationTimeline(path))
        {
            foreach (var phase in new[] { "WaitingForCapacity", "BranchStarted", "ServerInitialized", "ThreadReady",
                "TurnAccepted", "BranchCompleted", "BranchCancelled", "BranchSkipped", "BranchFailed" })
                timeline.Record("provider_progress", new(Provider: "Codex CLI", Outcome: phase));
        }
        await using var reader = new TranslationActivityReader(path);
        var entries = (await reader.ReadAvailableAsync()).Entries;
        Assert.Equal(9, entries.Count);
        Assert.All(entries, e => { Assert.Equal("Codex CLI", e.Provider); Assert.NotEqual("翻译服务进度", e.Title); });
        Assert.Equal(TranslationActivityCategory.Queue, entries[0].Category);
        Assert.Equal(TranslationActivityCategory.Failure, entries[^1].Category);
    }

    private static TranslationCoordinator CreateCoordinator(TestDirectory directory, ITranslationProvider provider,
        TranslationTimeline? timeline = null) => new(new TranslationCache(directory.File("translations.json")), provider,
            Settings(), minimumRequestInterval: TimeSpan.Zero, timeline: timeline);
    private static AppSettings Settings() => new() { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
    private static Task<string?> Live(TranslationCoordinator coordinator, string text) => coordinator.RequestAsync(
        "dialogue", text, priority: TranslationCoordinator.RequestPriority.Live);
    private static GameInfo Game(TestDirectory directory) => new(GameEngineKind.RenPy, directory.File("fake.exe"),
        directory.Path, directory.Path, "test");
    private static async Task Until(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timeout.Elapsed < TimeSpan.FromSeconds(5), "Timed out waiting for the controlled provider state.");
            await Task.Delay(10);
        }
    }

    private sealed record ObservedEvent(string Event, string? Provider, string? Outcome, long? Pass, long? Attempt);
    private static ObservedEvent[] ReadEvents(string path) => ReadSharedLines(path).Select(line =>
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        string? Text(string key) => root.TryGetProperty(key, out var value) ? value.GetString() : null;
        long? Count(string key) => root.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object
            && counts.TryGetProperty(key, out var value) ? value.GetInt64() : null;
        return new ObservedEvent(Text("event")!, Text("provider"), Text("outcome"), Count("pass"), Count("attempt"));
    }).ToArray();

    private static IEnumerable<string> ReadSharedLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    private sealed class ProbeProvider(string name, bool blocked = false, bool fail = false, bool report = true) : ITranslationProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string DisplayName => name;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public async Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (report) progress?.Invoke(new(TranslationRequestStage.WaitingForResponseHeaders, "same phase", DateTimeOffset.UtcNow, items.Count));
            Started.TrySetResult();
            if (blocked) await Release.Task.WaitAsync(cancellationToken);
            if (fail) throw new TranslationProviderException("offline auth failure", false, "OFFLINE_AUTH", isConfigurationError: true);
            return items.ToDictionary(item => item.Id, _ => "测试译文");
        }
    }

    

    private sealed class ProbeHandler(Action assertBeforeSend, bool google = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            assertBeforeSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(google
                ? "{\"data\":{\"translations\":[{\"translatedText\":\"测试译文\"}]}}"
                : "[{\"translations\":[{\"text\":\"测试译文\",\"to\":\"zh-Hans\"}]}]", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class RuntimeFixture : IAsyncDisposable
    {
        public TranslationRuntime Runtime { get; }
        public TranslationCache Cache { get; }
        public RuntimeFixture(TestDirectory directory, ITranslationProvider provider, GameEngineKind engine = GameEngineKind.RenPy)
        {
            var settings = Settings();
            Cache = new TranslationCache(directory.File("translations.json"));
            var coordinator = new TranslationCoordinator(Cache, provider, settings, minimumRequestInterval: TimeSpan.Zero);
            var timeline = new TranslationTimeline(directory.File("timeline.jsonl"));
            var debug = new StreamWriter(directory.File("debug.log"));
            Runtime = (TranslationRuntime)typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single().Invoke([coordinator, new BridgeServer(coordinator), timeline, debug, directory.File("debug.log"),
                    directory.Path, new GameInfo(engine, directory.File("fake.exe"), directory.Path, directory.Path, "test"), Cache, settings]);
        }
        public Task RunCatalog(IReadOnlyList<CatalogEntry> entries, CancellationToken token = default) =>
            ((Task)typeof(TranslationRuntime).GetMethod("RunCatalogPretranslationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Runtime, [entries, token])!).WaitAsync(TimeSpan.FromSeconds(5));
        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "provider-activity-" + Guid.NewGuid().ToString("N"));
        public TestDirectory() => Directory.CreateDirectory(Path);
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
