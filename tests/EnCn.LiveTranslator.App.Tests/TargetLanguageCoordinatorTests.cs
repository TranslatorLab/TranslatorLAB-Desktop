using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class TargetLanguageCoordinatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "target-language-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task WrongLanguageStreamingResultCannotReachWaiterCacheOrProgressBeforeCorrection(int quality)
    {
        var provider = new GatedProvider((TranslationResultQuality)quality);
        var cache = NewCache();
        await using var coordinator = new TranslationCoordinator(cache, provider, Settings(), minimumRequestInterval: TimeSpan.Zero);
        try
        {
            var request = coordinator.RequestAsync("dialogue", "네");
            await provider.WrongResultEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted);
            Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "네", out _));
            Assert.Equal(0, coordinator.ProgressSnapshot.TranslatedLines);
            provider.Release.TrySetResult();
            Assert.Equal("是的。", await request.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "네", out var corrected));
            Assert.Equal("是的。", corrected);
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task RepeatedWrongLanguageIsRetriedOnlyOnceAndNeverCached()
    {
        var provider = new FixedProvider("안녕하세요 여행자님.");
        var cache = NewCache();
        await using var coordinator = new TranslationCoordinator(cache, provider, Settings(), minimumRequestInterval: TimeSpan.Zero);
        Assert.Null(await coordinator.RequestAsync("dialogue", "Hello, traveler.").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, provider.Calls);
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "Hello, traveler.", out _));
        Assert.Null(await coordinator.RequestAsync("dialogue", "Hello, traveler.").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData("ko", "dialogue", "Hello, traveler.", "안녕하세요 여행자님.")]
    [InlineData("zh-CN", "name", "Park Jimin", "박지민")]
    [InlineData("zh-CN", "dialogue", "Hello", "你好。")]
    public async Task ValidKoreanTargetNamesAndChineseStillCompleteImmediately(string target, string kind, string source, string translation)
    {
        var cache = NewCache();
        var settings = Settings();
        settings.TargetLanguage = target;
        await using var coordinator = new TranslationCoordinator(cache, new FixedProvider(translation), settings, minimumRequestInterval: TimeSpan.Zero);
        Assert.Equal(translation, await coordinator.RequestAsync(kind, source).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(cache.TryGet("en", target, kind, source, out var actual));
        Assert.Equal(translation, actual);
    }

    private TranslationCache NewCache() => new(Path.Combine(_root, "translations.json"));
    private static AppSettings Settings() => new() { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };

    private sealed class GatedProvider(TranslationResultQuality quality) : IStreamingTranslationProvider, ITranslationProviderResultQuality
    {
        public TaskCompletionSource WrongResultEmitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string DisplayName => "offline target language probe";
        public TranslationResultQuality DefaultResultQuality => quality;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken token) => TranslateStreamingAsync(items, settings, progress, null, token);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? completed, CancellationToken token)
        {
            foreach (var item in items) completed?.Invoke(new(item.Id, "네!", quality));
            WrongResultEmitted.TrySetResult();
            await Release.Task.WaitAsync(token);
            foreach (var item in items) completed?.Invoke(new(item.Id, "是的。", quality));
            return items.ToDictionary(item => item.Id, _ => "是的。");
        }
    }

    private sealed class FixedProvider(string translated) : ITranslationProvider
    {
        public int Calls;
        public string DisplayName => "offline fixed language probe";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => translated));
        }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
