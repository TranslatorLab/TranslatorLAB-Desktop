using System.Reflection;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class StaticAdapterCatalogTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("adapter-catalog-").FullName;
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void CsvUsesOnlyEnglishAndKeepsActualSceneBoundaries()
    {
        var csv = """
            keys,en,th
            ui.load,"Load, please",อื่น
            story.v01.s01_intro.01.narration,One\ntwo,อื่น
            story.v01.s01_intro.02.name,Second,อื่น
            dlg.random.01,Pick one,อื่น
            story.v01.s02_town.01.name,Second,อื่น
            ui.duplicate,Skipped,อื่น
            ui.duplicate,Skipped again,อื่น
            ui.amount,{count},อื่น
            """;
        var entries = CreatorCsv.ReadStaticGodot(Encoding.UTF8.GetBytes(csv), "scope", default);
        Assert.Equal(["Load, please", "One\ntwo", "Second", "Pick one", "Second"], entries.Select(x => x.Text));
        var chapters = new StoryChapterIndex(entries, GameEngineKind.Godot).Chapters;
        Assert.Equal(2, chapters.Count);
        Assert.Equal([entries[1], entries[2]], chapters[0]);
        Assert.Same(entries[4], Assert.Single(chapters[1]));
        Assert.Empty(new StoryChapterIndex(entries, GameEngineKind.UnityIl2Cpp).Chapters);
        Assert.Throws<InvalidDataException>(() => CreatorCsv.ReadStaticGodot("keys,fr\nx,bonjour"u8.ToArray(), "scope", default));
        Assert.Throws<OperationCanceledException>(() => CreatorCsv.ReadStaticGodot([], "scope", new(true)));
    }

    [Fact]
    public void SerializedFieldsExcludeMethodNamesAndValidateLengths()
    {
        var adapter = new StaticAdapterCatalog(GameEngineKind.UnityIl2Cpp, "scope");
        var entries = new List<CatalogEntry>();
        var data = new byte[64];
        "Continue"u8.CopyTo(data.AsSpan(44));
        BitConverter.GetBytes(8).CopyTo(data, 40);
        adapter.ReadComponent("InvokeMethod", data, 123, entries);
        Assert.Empty(entries);
        adapter.ReadComponent("Say", data, 124, entries);
        Assert.Equal("Continue", Assert.Single(entries).Text);
        Assert.Equal("scope", entries[0].Context);
        Assert.Equal(0, entries[0].StoryChapter);
        BitConverter.GetBytes(int.MaxValue).CopyTo(data, 40);
        Assert.Throws<InvalidDataException>(() => adapter.ReadComponent("Say", data, 124, entries));
    }

    [Fact]
    public void UnsupportedLanguageAndEngineDoNotAdvertiseOfflineSupport()
    {
        var settings = Settings();
        var game = new GameInfo(GameEngineKind.UnityIl2Cpp, Path.Combine(_directory, "Mode [LIFE].exe"),
            _directory, _directory, "isolated");
        var first = StaticAdapterCatalog.For(game, settings, _directory);
        Assert.NotNull(first);
        Assert.NotEqual(first, StaticAdapterCatalog.For(game, settings, _directory + "-other"));
        Assert.Null(StaticAdapterCatalog.For(game with { Engine = GameEngineKind.UnityMono }, settings, _directory));
        Assert.Null(StaticAdapterCatalog.For(game with { ExecutablePath = "Other.exe" }, settings, _directory));
        settings.SourceLanguage = "ja";
        Assert.Null(StaticAdapterCatalog.For(game, settings, _directory));
        settings.SourceLanguage = "auto";
        settings.TargetLanguage = "en";
        Assert.Null(StaticAdapterCatalog.For(game, settings, _directory));
    }

    [Theory]
    [InlineData(false, "dialogue", "unity:mode-life:/Canvas/StoryText", "ui")]
    [InlineData(false, "ui", "unity:mode-life:/Canvas/Button", "ui")]
    [InlineData(true, "menu", "godot:res://menu.tscn", "ui")]
    [InlineData(true, "dialogue", "godot:res://intro.tscn", "dialogue")]
    public async Task OfflinePassPersistsAndBridgeReadsScopedFallbackAfterRestart(
        bool godot, string kind, string context, string offlineKind)
    {
        var engine = godot ? GameEngineKind.Godot : GameEngineKind.UnityIl2Cpp;
        var settings = Settings();
        settings.SourceLanguage = godot ? "en" : "auto";
        var adapter = new StaticAdapterCatalog(engine, "static-adapter:installation-v1");
        var provider = new Provider();
        var file = Path.Combine(_directory, "translations.json");
        const string text = "Proceed to the next room";
        var entries = new[] { new CatalogEntry(offlineKind, text, adapter.Context, "asset", "control") };
        var cache = new TranslationCache(file);
        var owner = new TranslationCoordinator(cache, provider, settings) { AdapterCatalog = adapter };
        var game = new GameInfo(engine, Path.Combine(_directory, "never-launched.exe"), _directory, _directory, "isolated");
        var timeline = new TranslationTimeline(Path.Combine(_directory, "timeline.jsonl"));
        var constructor = typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        await using (var runtime = (TranslationRuntime)constructor.Invoke([owner, new BridgeServer(owner, timeline: timeline),
                     timeline, TextWriter.Null, Path.Combine(_directory, "debug.log"), _directory, game, cache, settings]))
        {
            void Set(string name, object value) => typeof(TranslationRuntime)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runtime, value);
            Set("_writerLease", TranslationRuntime.AcquireWriterLease(_directory));
            Set("_catalogEntries", entries);
            Set("_catalogSourceBatchIndex", new CatalogSourceBatchIndex(entries));
            Set("_liveAttached", 0);
            runtime.SetOfflineTranslationEnabled(true);
            Assert.True(runtime.TryStartBackgroundWork());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!runtime.OfflineProgressSnapshot.IsFinished) await Task.Delay(10, timeout.Token);
            Assert.False(runtime.OfflineProgressSnapshot.HasError);
            Assert.Equal(1, runtime.OfflineProgressSnapshot.CompletedLines);
        }

        var saved = new TranslationCache(file);
        Assert.True(saved.TryGet(settings.SourceLanguage, "zh-CN", offlineKind, adapter.Context, text, out var result));
        Assert.Equal("前往下一个房间", result);
        Assert.False(saved.TryGet(settings.SourceLanguage, "zh-CN", offlineKind, "", text, out _));
        await using var live = new TranslationCoordinator(saved, provider, settings) { AdapterCatalog = adapter };
        var lookup = live.RequestWithState(kind, text, context, priority: TranslationCoordinator.RequestPriority.Live);
        Assert.Equal(TranslationCoordinator.RequestDisposition.CacheHit, lookup.Disposition);
        Assert.Equal(result, await lookup.Completion);
        Assert.Equal(1, provider.Requests);
        Assert.False(saved.TryGet(settings.SourceLanguage, "zh-CN", kind, context, text, out _));
        saved.Set(settings.SourceLanguage, "zh-CN", kind, context, text, "进入下一间屋子");
        Assert.Equal("进入下一间屋子", await live.RequestAsync(kind, text, context));
        Assert.Equal(1, provider.Requests);
    }

    [Fact]
    public async Task OtherProjectLanguageAndBridgeNeverConsumeStaticDraft()
    {
        var adapter = new StaticAdapterCatalog(GameEngineKind.Godot, "static-adapter:first-build");
        var cache = new TranslationCache(Path.Combine(_directory, "translations.json"));
        const string valid = "godot:res://main.tscn";
        cache.Set("en", "zh-CN", "ui", "static-adapter:other", "Other installation", "错用安装目录");
        cache.Set("auto", "zh-CN", "ui", adapter.Context, "Other pair", "错用语言");
        cache.Set("en", "zh-CN", "ui", adapter.Context, "Other bridge", "错用引擎");
        var provider = new Provider();
        await using var coordinator = new TranslationCoordinator(cache, provider, Settings()) { AdapterCatalog = adapter };
        Assert.Equal("前往下一个房间", await coordinator.RequestAsync("ui", "Other installation", valid));
        Assert.Equal("前往下一个房间", await coordinator.RequestAsync("ui", "Other pair", valid));
        Assert.Equal("前往下一个房间", await coordinator.RequestAsync("ui", "Other bridge", "unity:mode-life:/Canvas"));
        Assert.Equal(3, provider.Requests);
    }

    private static AppSettings Settings() => new()
    {
        SourceLanguage = "en", TargetLanguage = "zh-CN", PrimaryTranslationEngine = "offline", WorkerParallelism = 1
    };

    private sealed class Provider : ITranslationProvider
    {
        public int Requests;
        public string DisplayName => "Isolated fixture";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(i => i.Id, _ => "前往下一个房间"));
        }
    }
}
