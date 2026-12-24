using TranslatorLab.Shared;

namespace TranslatorLab.App.Tests;

public sealed class RuntimeUiCounterTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-counters-").FullName;
    private readonly AppSettings _settings = new() { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
    private readonly TranslationCache _cache;
    private readonly Probe _provider = new();
    private readonly TranslationCoordinator _coordinator;

    private sealed class Probe : ITranslationProvider, ITranslationProviderResultQuality
    {
        public int Calls;
        public string DisplayName => "UI probe";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyDictionary<string,string>>(new Dictionary<string,string>());
        }
    }

    public RuntimeUiCounterTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"),
            new RenPyNativeTranslationStore(_root, "en", "zh-CN"));
        _coordinator = new TranslationCoordinator(_cache, _provider, _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        Directory.Delete(_root, recursive:true);
    }

    private static CatalogEntry Row(string text, string kind = "ui") =>
        new(kind, text, "screen:stats", "game/status.rpy", "line:3");

    [Fact]
    public async Task ExistingUiCacheServesTheNumericBridgeKeyWithoutModelOrQualityPromotion()
    {
        const string source = "{size=-2}{b}Score: [points]{/b}{/size}";
        const string translation = "{size=-2}{b}分数：[points]{/b}{/size}";
        const string actual = "{size=-2}{b}Score: 100{/b}{/size}";
        var key = RuntimeTextSource.Normalize("ui", actual);
        _cache.Set("en", "zh-CN", "ui", source, translation);
        _coordinator.AttachChapters([Row(source), Row(source) with { Node="line:7" }], _root, GameEngineKind.RenPy);
        var request = _coordinator.RequestWithState("ui", key, priority:TranslationCoordinator.RequestPriority.Live);
        Assert.Equal(TranslationCoordinator.RequestDisposition.CacheHit, request.Disposition);
        Assert.Equal("{{size=-2}}{{b}}分数：{0}{{/b}}{{/size}}", await request.Completion);
        Assert.True(_cache.TryGetEntry("en", "zh-CN", "ui", key, out var hit));
        Assert.Equal(TranslationResultQuality.MachineDraft, hit.Quality);
        Assert.True(RuntimeTextTemplate.TryApply(key, hit.Text, actual.Replace("100","007"), out var rendered));
        Assert.Equal("{size=-2}{b}分数：007{/b}{/size}", rendered);
        Assert.True(_cache.TryGetEntry("en", "zh-CN", "ui", source, out var original));
        Assert.Equal(translation, original.Text);
        Assert.Equal(TranslationResultQuality.CodexFinal, original.Quality);
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public async Task OfflineRuntimeMissAndTemplateUseOnlyTheMatchingNativeUiLayer()
    {
        const string source = "{alpha=1}Cost: {color=00ff04}$[cost2]{/color}{/alpha}";
        const string actual = "{alpha=1}Cost: {color=00ff04}$235{/color}{/alpha}";
        const string translation = "{alpha=1}花费：{color=00ff04}$[cost2]{/color}{/alpha}";
        var key = RuntimeTextSource.Normalize("ui", actual);
        var raw = Row(actual) with { Source = "LiveTranslatorData/runtime-misses.tsv" };
        var rows = new[] { Row(source), raw, raw with { Text=key, Node="runtime-template:line:3" } };
        _coordinator.SetNativeSourceLanguageHint("en", "english");
        var layer = _coordinator.NativeIdentityContext("ui");
        _cache.Set("en", "zh-CN", "ui", source, translation);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy);
        Assert.False(_coordinator.TryReuseRuntimeUi("ui", layer, key, default, out _));
        _cache.Set("en", "zh-CN", "ui", layer, source, translation);
        Assert.False(_coordinator.TryReuseRuntimeUi("ui", layer, key, new CancellationToken(true), out _));
        await TranslationRuntime.PretranslateProjectAsync(rows, _coordinator, _cache, _settings, null, default);
        Assert.True(_cache.TryGet("en", "zh-CN", "ui", layer, actual, out var rendered));
        Assert.Equal(translation.Replace("[cost2]", "235"), rendered);
        Assert.True(_cache.TryGet("en", "zh-CN", "ui", layer, key, out _));
        Assert.Equal(0, _provider.Calls);
    }

    [Theory]
    [InlineData("Turn: [remaining]")]
    [InlineData("Turn: [hits + misses]")]
    [InlineData("Turn: 42")]
    public void ConflictingDisplayShapesVetoReuseEvenWhenOnlyOneIsCached(string rival)
    {
        _cache.Set("en", "zh-CN", "ui", "Turn: [turn]", "回合：[turn]");
        _coordinator.AttachChapters([Row("Turn: [turn]"), Row(rival)], _root, GameEngineKind.RenPy);
        Assert.False(_coordinator.TryReuseRuntimeUi("ui", "", "Turn: {0}", default, out _));
        Assert.False(_cache.TryGet("en", "zh-CN", "ui", "Turn: {0}", out _));
    }

    [Theory]
    [InlineData("Score: [a + b]")]
    [InlineData("Score: [obj.value]")]
    [InlineData("Score: [first] / [second]")]
    [InlineData("Score: [score!q]")]
    [InlineData("Score: [player_name]")]
    [InlineData("Name: [who]")]
    [InlineData("Player [points]")]
    [InlineData("{a=x}Score: [points]{/a}")]
    [InlineData("{b}Score: [points]{/i}")]
    public void DoesNotGuessComplexOrUnlabelledValues(string source) =>
        Assert.Null(RuntimeUiCounter.Create(source));

    [Theory]
    [InlineData("分数：{b}[value]{/b}")]
    [InlineData("分数：{b}[points][points]{/b}")]
    [InlineData("分数：{b}100{/b}")]
    [InlineData("分数：{i}[points]{/i}")]
    [InlineData("分数：[points]{b}{/b}")]
    public void PreservesTheOnlyVariableAndItsPositionAmongControls(string damaged)
    {
        var counter = RuntimeUiCounter.Create("Score: {b}[points]{/b}");
        Assert.NotNull(counter);
        Assert.Null(counter.Bind(damaged));
    }

    [Fact]
    public async Task NeverUsesNameMenuOrDialogueKeysAndDefersToExactEdits()
    {
        const string source = "Score: [points]";
        const string template = "Score: {0}";
        _coordinator.AttachChapters([Row(source)], _root, GameEngineKind.RenPy);
        foreach (var kind in new[] { "name", "menu", "dialogue" })
        {
            _cache.Set("en", "zh-CN", kind, source, "分数：[points]");
            Assert.False(_coordinator.TryReuseRuntimeUi(kind, "", template, default, out _));
        }
        Assert.False(_coordinator.TryReuseRuntimeUi("ui", "", template, default, out _));
        _cache.Set("en", "zh-CN", "ui", source, "分数：[points]");
        Assert.False(_coordinator.TryReuseRuntimeUi("ui", "", "score: {0}", default, out _));
        Assert.False(_coordinator.TryReuseRuntimeUi("ui", "", "{{b}}Score: {0}{{/b}}", default, out _));
        _cache.Set("en", "zh-CN", "ui", template, "积分：{0}");
        Assert.Equal("积分：{0}", await _coordinator.RequestWithState("ui", template).Completion);
        Assert.Equal(0, _provider.Calls);
    }
}
