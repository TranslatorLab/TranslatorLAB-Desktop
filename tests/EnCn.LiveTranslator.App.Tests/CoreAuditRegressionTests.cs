using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CoreAuditRegressionTests
{
    [Theory]
    [InlineData("{\"version\":5,\"entries\":{\"saved\":\"保留译文\"},")]
    [InlineData("null")]
    [InlineData("{\"version\":5,\"entries\":null}")]
    [InlineData("{\"version\":5,\"entries\":{},\"qualities\":{\"saved\":\"broken\"}}")]
    public void ExistingInvalidCacheFailsClosedWithoutChangingItsBytes(string json)
    {
        using var directory = new TestDirectory();
        var path = directory.File("translations.json");
        var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        File.WriteAllBytes(path, original);
        var exception = Assert.Throws<IOException>(() => new TranslationCache(path));
        Assert.Contains("已保留原文件", exception.Message);
        Assert.NotNull(exception.InnerException);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void TemporarilyUnreadableExistingCacheIsNotTreatedAsMissing()
    {
        using var directory = new TestDirectory();
        var path = directory.File("translations.json");
        var original = "{\"version\":5,\"entries\":{\"saved\":\"保留译文\"}}"u8.ToArray();
        File.WriteAllBytes(path, original);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => new TranslationCache(path));
        }
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(1, new TranslationCache(path).Count);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task NullQualityMapKeepsNamesAndLegacyEntriesThroughMigration(int version, bool contextualName)
    {
        using var directory = new TestDirectory();
        var path = directory.File("translations.json");
        var name = contextualName ? string.Join('\u001e', "en", "zh-CN", "name", "scene", "Anna")
            : TranslationCache.Key("en", "zh-CN", "name", "Anna");
        var line = TranslationCache.Key("en", "zh-CN", "dialogue", "Hello.");
        var otherPair = TranslationCache.Key("en", "ru", "dialogue", "Hello.");
        File.WriteAllText(path, JsonSerializer.Serialize(new { version,
            entries = new Dictionary<string, string> { [name] = "安娜", [line] = "你好。", [otherPair] = "Привет." },
            qualities = (object?)null, sharedUi = (object?)null }));
        var original = File.ReadAllBytes(path);
        var cache = new TranslationCache(path);
        Assert.Equal(3, cache.Count);
        Assert.True(cache.TryGetEntry("en", "zh-CN", "name", "unrelated scene", "Anna", out var entry));
        Assert.Equal("安娜", entry.Text);
        Assert.Equal(TranslationResultQuality.CodexFinal, entry.Quality);
        Assert.Equal(original, File.ReadAllBytes(path));
        await cache.SavePendingAsync(CancellationToken.None);
        var reopened = new TranslationCache(path);
        Assert.Equal(3, reopened.Count);
        Assert.True(reopened.TryGet("en", "ru", "dialogue", "Hello.", out var other));
        Assert.Equal("Привет.", other);
    }

    [Fact]
    public async Task LegacyJsonWithNullQualitiesStillMigratesIntoNativeSourceWithoutLosingOtherPairs()
    {
        using var directory = new TestDirectory();
        var game = directory.File("game");
        Directory.CreateDirectory(game);
        var path = directory.File("translations.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { version = 4,
            entries = new Dictionary<string, string>
            {
                [string.Join('\u001e', "en", "zh-CN", "name", "scene", "Anna")] = "安娜",
                [TranslationCache.Key("en", "zh-CN", "dialogue", "Hello.")] = "你好。",
                [TranslationCache.Key("en", "ru", "dialogue", "Hello.")] = "Привет.",
            }, qualities = (object?)null }));
        var original = File.ReadAllBytes(path);
        var native = new RenPyNativeTranslationStore(game, "en", "zh-CN");
        var cache = new TranslationCache(path, native);
        Assert.Equal(3, cache.Count);
        Assert.Equal(original, File.ReadAllBytes(path + ".before-native-v1.json"));
        await cache.SavePendingAsync(CancellationToken.None);
        Assert.NotNull(native.Load());
        var reopened = new TranslationCache(path, native);
        Assert.Equal(3, reopened.Count);
        Assert.True(reopened.TryGet("en", "zh-CN", "name", "Anna", out var name));
        Assert.Equal("安娜", name);
        Assert.True(reopened.TryGet("en", "ru", "dialogue", "Hello.", out var other));
        Assert.Equal("Привет.", other);
    }

    [Theory]
    [InlineData("ja", "無料")]
    [InlineData("ja-JP", "名前")]
    [InlineData("JA_jp", "彼女")]
    public async Task ExplicitJapaneseHanTextReachesInferenceInsteadOfNativeChineseBypass(string source, string text)
    {
        using var directory = new TestDirectory();
        Assert.False(NativeTextPolicy.IsAlreadyChinese(text, "zh-CN", source));
        var plan = OfflineTextPlan.Create([new("item", "ui", text)], sourceLanguage: source, targetLanguage: "zh-CN");
        Assert.Equal(text, Assert.Single(plan.Texts));
        var provider = new ControlledProvider((_, _) => "正确译文");
        await using var coordinator = new TranslationCoordinator(new TranslationCache(directory.File("cache.json")),
            provider, new AppSettings { SourceLanguage = source });
        var request = coordinator.RequestWithState("ui", text, priority: TranslationCoordinator.RequestPriority.Live);
        Assert.Equal(TranslationCoordinator.RequestDisposition.Queued, request.Disposition);
        Assert.Equal("正确译文", await request.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("auto")]
    public async Task ExistingChineseBypassKeepsItsPolicyAndReportsLanguageAndReason(string source)
    {
        using var directory = new TestDirectory();
        var log = directory.File("timeline.jsonl");
        using var timeline = new TranslationTimeline(log);
        var provider = new ControlledProvider((_, _) => throw new InvalidOperationException("Must not infer existing Chinese."));
        await using (var coordinator = new TranslationCoordinator(new TranslationCache(directory.File("cache.json")),
            provider, new AppSettings { SourceLanguage = source }, timeline: timeline))
        {
            Assert.Equal("已有中文", await coordinator.RequestAsync("ui", "已有中文"));
            Assert.Equal(0, provider.Calls);
        }
        Assert.True(timeline.Flush());
        timeline.Dispose();
        var bypass = Assert.Single(ReadEvents(log).Where(item => item.GetProperty("event").GetString() == "native_text_bypass"));
        Assert.Contains("source_language=" + source, bypass.GetProperty("detail").GetString());
        Assert.Contains("target_language=zh-CN", bypass.GetProperty("detail").GetString());
        Assert.Contains("reason=existing_chinese_script", bypass.GetProperty("detail").GetString());
        Assert.DoesNotContain(ReadEvents(log), item => item.GetProperty("event").GetString() == "cache_hit");
    }

    [Theory]
    [InlineData("PROCESS_FAILED", "ServiceUnavailable")]
    [InlineData("INFERENCE_FAILED", "ServiceUnavailable")]
    [InlineData("TIMEOUT", "Timeout")]
    public async Task TemporaryOfflineFailureRetriesWithinBudgetAndRecaptureCanRecover(string code, string kind)
    {
        using var directory = new TestDirectory();
        var failure = OfflineTranslationProvider.Failure("Temporary worker failure.", code);
        Assert.True(failure.IsTransient);
        Assert.Equal(kind, failure.FailureKind.ToString());
        var inner = new ControlledProvider((call, _) => call <= 4 ? throw failure : "恢复译文");
        var provider = new ResilientTranslationProvider(inner, transientDelay: TimeSpan.FromMilliseconds(1));
        var log = directory.File("timeline.jsonl");
        using var timeline = new TranslationTimeline(log);
        await using (var coordinator = Coordinator(directory, provider, timeline))
        {
            Assert.Null(await Live(coordinator, "Recover this sentence."));
            Assert.Equal(4, inner.Calls);
            Assert.False(coordinator.IsProviderCircuitOpen);
            var recapture = coordinator.RequestWithState("dialogue", "Recover this sentence.", priority: TranslationCoordinator.RequestPriority.Live);
            Assert.Equal(TranslationCoordinator.RequestDisposition.Queued, recapture.Disposition);
            Assert.Equal("恢复译文", await recapture.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(5, inner.Calls);
        }
        Assert.True(timeline.Flush());
        timeline.Dispose();
        var events = ReadEvents(log);
        var errors = events.Where(item => item.GetProperty("event").GetString() == "provider_error"
            && item.GetProperty("outcome").GetString() == "OFFLINE_" + code).ToArray();
        Assert.Equal(4, errors.Length);
        Assert.Equal(new[] { 1, 2, 3, 4 }, errors.Select(item => item.GetProperty("counts").GetProperty("attempt").GetInt32()));
        Assert.All(errors, item => Assert.Contains("retryable=True", item.GetProperty("detail").GetString()));
        Assert.DoesNotContain(events, item => item.GetProperty("event").GetString() == "request_marked_rejected");
    }

    [Theory]
    [InlineData("INVALID_RESPONSE")]
    [InlineData("OUTPUT_LIMIT")]
    [InlineData("INPUT_INVALID")]
    public async Task InvalidContentRemainsBoundedAndReportsItsRejectionReason(string code)
    {
        using var directory = new TestDirectory();
        var failure = OfflineTranslationProvider.Failure("Invalid content.", code);
        Assert.False(failure.IsTransient);
        var provider = new ControlledProvider((_, _) => throw failure);
        var log = directory.File("timeline.jsonl");
        using var timeline = new TranslationTimeline(log);
        await using (var coordinator = Coordinator(directory, provider, timeline))
        {
            Assert.Null(await Live(coordinator, "Rejected sentence."));
            var recapture = coordinator.RequestWithState("dialogue", "Rejected sentence.", priority: TranslationCoordinator.RequestPriority.Live);
            Assert.Equal(TranslationCoordinator.RequestDisposition.Rejected, recapture.Disposition);
            Assert.Equal(1, provider.Calls);
            Assert.False(coordinator.IsProviderCircuitOpen);
        }
        Assert.True(timeline.Flush());
        timeline.Dispose();
        var rejected = Assert.Single(ReadEvents(log).Where(item => item.GetProperty("event").GetString() == "request_marked_rejected"));
        Assert.Equal("OFFLINE_" + code, rejected.GetProperty("outcome").GetString());
        Assert.Contains("retryable=False", rejected.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("INFERENCE_FAILED", true)]
    [InlineData("INVALID_OUTPUT", false)]
    [InlineData("INPUT_LIMIT", false)]
    public async Task WorkerErrorFrameDistinguishesTransportFailureFromInvalidOutput(string code, bool retryable)
    {
        var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync("request", 1,
            () => Task.FromResult(JsonDocument.Parse(JsonSerializer.Serialize(new { id = "request", error = code }))),
            null, CancellationToken.None));
        Assert.Equal(retryable, failure.IsTransient);
    }

    [Fact]
    public async Task WrongRequestIdentityIsInvalidProtocolRatherThanRetryableInferenceFailure()
    {
        var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync("request", 1,
            () => Task.FromResult(JsonDocument.Parse("{\"id\":\"another\",\"texts\":[\"错误身份\"]}")), null, CancellationToken.None));
        Assert.Equal("OFFLINE_INVALID_RESPONSE", failure.ErrorCode);
        Assert.False(failure.IsTransient);
    }

    private static TranslationCoordinator Coordinator(TestDirectory directory, ITranslationProvider provider, TranslationTimeline? timeline = null) =>
        new(new TranslationCache(directory.File("cache.json")), provider, new AppSettings(),
            minimumRequestInterval: TimeSpan.Zero, transientRetryBaseDelay: TimeSpan.FromMilliseconds(1), timeline: timeline);
    private static Task<string?> Live(TranslationCoordinator coordinator, string text) => coordinator.RequestAsync("dialogue", text,
        priority: TranslationCoordinator.RequestPriority.Live).WaitAsync(TimeSpan.FromSeconds(5));
    private static JsonElement[] ReadEvents(string path) => File.ReadAllLines(path).Select(line =>
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }).ToArray();

    private sealed class ControlledProvider(Func<int, IReadOnlyList<TranslationRequestItem>, string> handle) :
        ITranslationProvider, ITranslationProviderResultQuality
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string DisplayName => "HY-MT2";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            var output = handle(Interlocked.Increment(ref _calls), items);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => output));
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly string _root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(
            Environment.GetEnvironmentVariable("EN_CN_LT_AUDIT_TEST_ROOT") ?? System.IO.Path.GetTempPath()));
        public string Path { get; }
        public TestDirectory()
        {
            Path = System.IO.Path.Combine(_root, "core-audit-regression-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            if (!System.IO.Path.GetFullPath(Path).StartsWith(_root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Test directory escaped its temporary root.");
            Directory.Delete(Path, recursive: true);
        }
    }
}

