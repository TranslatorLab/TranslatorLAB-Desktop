using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyInheritedLanguageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lt-inherited-" + Guid.NewGuid().ToString("N"));
    private string Game => Path.Combine(_root, "game");
    private string CachePath => Path.Combine(_root, "data", "translations.json");
    private RenPyNativeTranslationStore Store() => new(Game, "en", "zh-CN");
    private string Strings => Path.Combine(Store().ManagedDirectory, "strings.rpy");
    public RenPyInheritedLanguageTests()
    {
        Directory.CreateDirectory(Path.Combine(Game, "tl", "english"));
        File.WriteAllText(Path.Combine(Game, "tl", "english", "story.rpy"), """
            translate english start_fixture:
                # n "문이 열려 있습니다."
                n "The door is open."

            translate english strings:
                old "지도"
                new "Map"
                old "숨김"
                new ""
            """);
    }
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task EmptyCacheRendersInheritedStringsWithoutCountingThemAsTranslated()
    {
        var cache = new TranslationCache(CachePath, Store());
        await cache.SaveAsync(default);
        var text = File.ReadAllText(Strings);
        Assert.Contains("old \"지도\"\n    new \"Map\"", text);
        Assert.Contains("old \"숨김\"\n    new \"\"", text);
        var reloaded = new TranslationCache(CachePath, Store());
        Assert.Equal(0, reloaded.Count);
        Assert.Empty(Store().Load()!.SharedUi);
        Assert.Empty(Store().Load()!.Entries);
    }

    [Fact]
    public async Task ChineseResultComposesOriginalUiAliasInOneLookupAndDoesNotInflateCache()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.Set("en", "zh-CN", "ui", "Map", "地图");
        await cache.SaveAsync(default);
        var text = File.ReadAllText(Strings);
        Assert.Contains("old \"Map\"\n    new \"地图\"", text);
        Assert.Contains("old \"지도\"\n    new \"地图\"", text);
        var loaded = new TranslationCache(CachePath, Store());
        Assert.Equal(1, loaded.Count);
        Assert.False(loaded.TryGet("en", "zh-CN", "dialogue", "지도", out _));
        Assert.True(loaded.TryGet("en", "zh-CN", "ui", "Map", out var value));
        Assert.Equal("地图", value);
        await loaded.SaveAsync(default);
        Assert.Contains("old \"지도\"\n    new \"地图\"", File.ReadAllText(Strings));
        Assert.Single(Store().Load()!.Entries);
    }

    [Fact]
    public async Task HumanEditOfInheritedPairIsPreservedAsCurated()
    {
        var cache = new TranslationCache(CachePath, Store());
        await cache.SaveAsync(default);
        File.WriteAllText(Strings, File.ReadAllText(Strings).Replace("new \"Map\"", "new \"地图界面\""));
        var next = new TranslationCache(CachePath, Store());
        Assert.True(next.TryGetEntry("en", "zh-CN", "dialogue", "지도", out var item));
        Assert.Equal("地图界面", item.Text);
        Assert.Equal(TranslationResultQuality.Curated, item.Quality);
        await next.SaveAsync(default);
        Assert.Contains("new \"地图界面\"", File.ReadAllText(Strings));
    }

    [Fact]
    public async Task StandaloneFallbackKeepsDialogueIdentityAndUntranslatedUiAfterReimport()
    {
        var store = Store();
        var cache = new TranslationCache(CachePath, store);
        await cache.SaveAsync(default);
        var fallback = Encoding.UTF8.GetString(RenPySourceLanguageFallback.Render(store.LanguageName, store.ResolveSourceLayer()));
        Assert.Contains("translate live_translator_schinese start_fixture:", fallback);
        Assert.Contains("    n \"The door is open.\"", fallback);
        Assert.DoesNotContain("translate english", fallback);
        var standalone = Assert.Single((await store.GetStandaloneSnapshotAsync()).Files);
        File.WriteAllBytes(Strings, standalone.Contents);
        var loaded = new TranslationCache(CachePath, Store());
        Assert.Equal(0, loaded.Count);
        Assert.Empty(Store().Load()!.Entries);
        await loaded.SaveAsync(default);
        Assert.Contains("new \"Map\"", File.ReadAllText(Strings));
    }

    [Fact]
    public async Task SupportOwnsFallbackAndPreservesHumanEdits()
    {
        var resources = Path.Combine(_root, "fonts");
        Directory.CreateDirectory(resources);
        File.WriteAllBytes(Path.Combine(resources, "NotoSansCJKsc-Regular.otf"), Encoding.ASCII.GetBytes("OTTO-synthetic-font-fixture"));
        File.WriteAllText(Path.Combine(resources, "OFL.txt"), "SIL OPEN FONT LICENSE\nSynthetic fixture only");
        var service = new RenPyNativePackageService(resources);
        await service.PrepareSupportAsync(Store(), "zh-CN");
        var path = Path.Combine(Game, "tl/live_translator_schinese/zz_live_translator_source_fallback.rpy");
        Assert.Contains("The door is open.", File.ReadAllText(path));
        File.AppendAllText(path, "\n# user edit\n");
        await Assert.ThrowsAsync<IOException>(() => service.PrepareSupportAsync(Store(), "zh-CN"));
        Assert.Contains("# user edit", File.ReadAllText(path));
    }

    [Fact]
    public async Task RemovedSourceLayerClearsOnlyPreviouslyOwnedFallback()
    {
        var resources = Path.Combine(_root, "fonts");
        Directory.CreateDirectory(resources);
        File.WriteAllBytes(Path.Combine(resources, "NotoSansCJKsc-Regular.otf"), Encoding.ASCII.GetBytes("OTTO-synthetic-font-fixture"));
        File.WriteAllText(Path.Combine(resources, "OFL.txt"), "SIL OPEN FONT LICENSE\nSynthetic fixture only");
        var service = new RenPyNativePackageService(resources);
        await service.PrepareSupportAsync(Store(), "zh-CN");
        File.Delete(Path.Combine(Game, "tl/english/story.rpy"));
        await service.PrepareSupportAsync(Store(), "zh-CN");
        var text = File.ReadAllText(Path.Combine(Game, "tl/live_translator_schinese/zz_live_translator_source_fallback.rpy"));
        Assert.DoesNotContain("translate live_translator_schinese start_fixture:", text);
    }
}
