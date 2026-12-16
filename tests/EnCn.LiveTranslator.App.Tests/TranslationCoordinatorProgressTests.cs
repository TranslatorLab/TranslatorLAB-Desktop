namespace EnCn.LiveTranslator.App.Tests;

public sealed class TranslationCoordinatorProgressTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "translation-progress-integration-" + Guid.NewGuid().ToString("N"));

    

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 1)]
    public async Task StandaloneProvidersHaveNoSecondServiceRow(int quality, long refined)
    {
        await using var coordinator = new TranslationCoordinator(NewCache(), new FakeProvider((TranslationResultQuality)quality),
            Settings(), minimumRequestInterval: TimeSpan.Zero);
        Assert.NotNull(await coordinator.RequestAsync("dialogue", "A standalone sentence.").WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, coordinator.ProgressSnapshot.TranslatedLines);
        Assert.Equal(refined, coordinator.ProgressSnapshot.RefinedLines);
        Assert.False(coordinator.ProgressSnapshot.RefinementAvailable);
    }

    [Fact]
    public async Task CacheHitAndDifferentContextAreCountedByActualRequestIdentity()
    {
        var cache = NewCache();
        cache.Set("en", "zh-CN", "dialogue", "scene one", "A line.", "现有译文");
        await using var coordinator = new TranslationCoordinator(cache, new FakeProvider(TranslationResultQuality.CodexFinal),
            Settings(), minimumRequestInterval: TimeSpan.Zero);
        await coordinator.RequestAsync("dialogue", "A line.", "scene one");
        Assert.Equal(1, coordinator.ProgressSnapshot.TranslatedLines);
        Assert.Equal(0, coordinator.ProgressSnapshot.SessionNewlyTranslatedLines);
        await coordinator.RequestAsync("dialogue", "A line.", "scene two").WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, coordinator.ProgressSnapshot.TotalKnownLines);
        Assert.Equal(2, coordinator.ProgressSnapshot.TranslatedLines);
        Assert.Equal(1, coordinator.ProgressSnapshot.SessionNewlyTranslatedLines);
    }

    private TranslationCache NewCache() => new(Path.Combine(_root, Guid.NewGuid().ToString("N"), "translations.json"));
    private static AppSettings Settings() => new() { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };

    private sealed class FakeProvider(TranslationResultQuality quality,
        Func<IReadOnlyList<TranslationRequestItem>, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? run = null)
        : ITranslationProvider, ITranslationProviderResultQuality
    {
        public string DisplayName => "progress test " + quality;
        public TranslationResultQuality DefaultResultQuality => quality;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            run?.Invoke(items, cancellationToken) ?? Task.FromResult<IReadOnlyDictionary<string, string>>(
                items.ToDictionary(item => item.Id, _ => "初译文本"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
