using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CommonGameUiTests
{
    [Fact]
    public async Task TwoFreshGamesReadCuratedMenusWithoutEitherProviderBeingCalled()
    {
        using var files = new CacheFiles();
        var fast = new CountingProvider();
        var slow = new CountingProvider();
        for (var game = 0; game < 2; game++)
        {
            var cache = files.Cache("game" + game);
            await using var coordinator = new TranslationCoordinator(cache,
                fast, new AppSettings { PrimaryTranslationEngine = "test" });
            foreach (var label in new[] { "Load", "LOAD", " load " })
            {
                var result = coordinator.RequestWithState("ui", label, context: "menu:main");
                Assert.Equal(TranslationCoordinator.RequestDisposition.CacheHit, result.Disposition);
                Assert.Equal("读取存档", await result.Completion);
            }
            Assert.Equal("开始游戏", await coordinator.RequestAsync("ui", "New Game", context: "menu:main"));
            Assert.Equal("{color=#fff}{b}读取存档{/b}{/color}",
                await coordinator.RequestAsync("ui", "{color=#fff}{b}Load{/b}{/color}", context: "menu:main"));
            Assert.Equal("<color=#fff><b>读取存档</b></color>",
                await coordinator.RequestAsync("ui", "<color=#fff><b>Load</b></color>", context: "menu:main"));
        }
        Assert.Equal(0, fast.CallCount);
        Assert.Equal(0, slow.CallCount);
    }

    [Theory]
    [InlineData("Save","存档")]
    [InlineData("Load Day","加载当天存档")]
    [InlineData("Setting","设置")]
    public void StrictMenuOnly(string source,string expected)
    {
        using var files=new CacheFiles();
        var cache=files.Cache("menu");
        cache.InstallSharedUi("en","zh");
        Assert.True(cache.TryGet("en","zh","ui","menu:main",source,out var result));
        Assert.Equal(expected,result);
        Assert.False(cache.TryGet("en","zh","ui","phone",source,out _));
        Assert.False(cache.TryGet("en","zh","menu","menu:main",source,out _));
        Assert.False(cache.TryGet("en","zh","ui","menu:main","Save someone",out _));
    }

    [Fact]
    public void ExistingMachineLoadCannotOverrideTheReviewedInterfaceMeaning()
    {
        using var files = new CacheFiles();
        var cache = files.Cache("old");
        cache.Publish("en", "zh", "ui", "", "Load", "负载", TranslationResultQuality.MachineDraft, true);
        cache.InstallSharedUi("en", "zh");
        Assert.True(cache.TryGetEntry("en", "zh", "ui", "menu:main", "Load", out var result));
        Assert.Equal("读取存档", result.Text);
        Assert.Equal(TranslationResultQuality.Curated, result.Quality);
        cache.Set("en", "zh", "ui", "Load", "载荷");
        Assert.True(cache.TryGet("en", "zh", "ui", "menu:main", "Load", out var stillCurated));
        Assert.Equal("读取存档", stillCurated);
    }

    [Theory]
    [InlineData("ui", "Load")]
    [InlineData("ui", "Save")]
    [InlineData("ui", "Save someone")]
    [InlineData("ui", "Heavy load")]
    [InlineData("dialogue", "Load")]
    [InlineData("menu", "Load")]
    [InlineData("name", "Load")]
    [InlineData("script", "Load")]
    [InlineData("ui", "Load the truck.")]
    [InlineData("ui", "CPU Load")]
    [InlineData("ui", "{a=path}Load{/a}")]
    [InlineData("ui", "{b}Load{/i}")]
    public void SharedLabelsNeverReplaceOtherKindsOrLongerSentences(string kind, string text)
    {
        using var files = new CacheFiles();
        var cache = files.Cache("scoped");
        cache.InstallSharedUi("en", "zh");
        Assert.False(cache.TryGetEntry("en", "zh", kind, text, out _));
    }

    [Theory]
    [InlineData("en", "zh", true)]
    [InlineData("en-US", "zh-CN", true)]
    [InlineData("auto", "zh-Hans", true)]
    [InlineData("en", "zh-TW", false)]
    [InlineData("ja", "zh", false)]
    [InlineData("en", "ja", false)]
    public void SharedLabelsRespectTheSelectedLanguagePair(string source, string target, bool supported)
    {
        using var files = new CacheFiles();
        var cache = files.Cache("languages");
        Assert.Equal(supported, cache.InstallSharedUi(source, target));
        Assert.Equal(supported, cache.TryGet(source, target, "ui", "menu:main", "Load", out _));
    }

    [Fact]
    public async Task SnapshotUsesAnIsolatedKindAndReloadDoesNotReinstallIdenticalLexicon()
    {
        using var files = new CacheFiles();
        var cache = files.Cache("persisted");
        Assert.True(cache.InstallSharedUi("en", "zh"));
        var revision = cache.Revision;
        Assert.False(cache.InstallSharedUi("en", "zh"));
        Assert.Equal(revision, cache.Revision);
        await cache.SavePendingAsync(CancellationToken.None);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(cache.Path));
        Assert.Equal("读取存档", document.RootElement.GetProperty("sharedUi")
            .GetProperty(TranslationCache.Key("en", "zh", CommonGameUiTranslations.CacheKind, "load")).GetString());
        Assert.Empty(document.RootElement.GetProperty("entries").EnumerateObject());
        var reloaded = new TranslationCache(cache.Path);
        Assert.False(reloaded.InstallSharedUi("en", "zh"));
        Assert.True(reloaded.TryGetEntry("en", "zh", "ui", "menu:load", "Load", out var result));
        Assert.Equal(TranslationResultQuality.Curated, result.Quality);
    }

    [Fact]
    public async Task OldSharedEntriesOutsideTheReviewedListAreRemovedWithoutTouchingDialogue()
    {
        using var files = new CacheFiles();
        var cache = files.Cache("old-shared");
        cache.Set("en", "zh", "shared_ui", "load the truck.", "错误的过时词条");
        cache.Set("en", "zh", "dialogue", "load the truck.", "装车。");
        cache.Publish("en", "zh", "shared_ui", "", "load", "负载", TranslationResultQuality.MachineDraft, true);
        Assert.False(cache.TryGet("en", "zh", "ui", "Load", out _));
        Assert.False(cache.TryGet("en", "zh", "ui", "load the truck.", out _));
        await cache.SavePendingAsync(CancellationToken.None);
        cache = new TranslationCache(cache.Path);
        cache.InstallSharedUi("en", "zh");
        Assert.True(cache.TryGet("en", "zh", "dialogue", "load the truck.", out var dialogue));
        Assert.Equal("装车。", dialogue);
        Assert.False(cache.TryGet("en", "zh", "shared_ui", "load the truck.", out _));
        await cache.SavePendingAsync(CancellationToken.None);
        var reloaded = new TranslationCache(cache.Path);
        Assert.False(reloaded.TryGet("en", "zh", "ui", "load the truck.", out _));
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(cache.Path));
        Assert.False(document.RootElement.GetProperty("sharedUi").TryGetProperty(
            TranslationCache.Key("en", "zh", "shared_ui", "load the truck."), out _));
    }

    private sealed class CountingProvider : ITranslationProvider
    {
        public int CallCount;
        public string DisplayName => "Unexpected network stand-in";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref CallCount);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(
                items.ToDictionary(value => value.Id, _ => "unexpected provider output"));
        }
    }

    private sealed class CacheFiles : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "shared-ui-" + Guid.NewGuid().ToString("N"));
        internal TranslationCache Cache(string game) => new(Path.Combine(_root, game, "translations.json"));
        public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
    }
}
