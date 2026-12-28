using System.Text.Json;
using TranslatorLab.Adapters;

namespace TranslatorLab.App.Tests;

public sealed class RenPySavePageTabTests : IDisposable
{
    private const string Auto = "{#auto_page}А"; // Cyrillic
    private const string Wrong = "{#auto_page}阿";
    private const string Screen = "screen:file_slots";
    private const string Literal = "compiled-literal:screens.rpyc:";
    private static readonly string Scope = RenPyNativeLanguageContext.Scope("", "");
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("renpy-page-tab-");
    private string FilePath => Path.Combine(root.FullName, "translations.json");
    public void Dispose() => root.Delete(true);
    private RenPyNativeTranslationStore Store(string source = "auto", string target = "zh-CN") =>
        new(root.CreateSubdirectory("game").FullName, source, target, "translated", sourceLayerResolved: true);

    [Theory]
    [InlineData("auto", "zh-CN", Auto, "{#auto_page}自")]
    [InlineData("auto", "zh-CN", "{#quick_page}Б", "{#quick_page}快")]
    [InlineData("ru", "zh-TW", Auto, "{#auto_page}自")]
    [InlineData("ru", "zh-TW", "{#quick_page}Б", "{#quick_page}快")]
    [InlineData("en", "zh-CN", "{#auto_page}A", "{#auto_page}自")]
    [InlineData("en", "zh-TW", "{#quick_page}Q", "{#quick_page}快")]
    public async Task ExactTabsKeepTheDisambiguatorAndPersist(string source, string target, string text, string expected)
    {
        var store = Store(source, target);
        var cache = new TranslationCache(FilePath, store);
        foreach (var (kind, context) in new[] { ("menu", Scope), ("menu", Screen), ("ui", Literal) })
        {
            Assert.True(TranslationRuntime.CacheSatisfiesProvider(cache, TranslationResultQuality.MachineDraft,
                source, target, kind, context, text));
            Assert.True(cache.TryGetEntry(source, target, kind, context, text, out var hit));
            Assert.Equal(expected, hit.Text);
            Assert.True(RenPyTextProtector.HasSameRenPyControls(text, hit.Text));
        }
        await cache.SavePendingAsync(default);
        var data = File.ReadAllText(Path.Combine(store.ManagedDirectory, "strings.rpy"));
        Assert.Contains("old \"" + text + "\"", data);
        Assert.Contains("new \"" + expected + "\"", data);
        var again = new TranslationCache(FilePath, Store(source, target));
        Assert.Equal(3, again.Count);
        Assert.True(again.TryGetEntry(source, target, "menu", Scope, text, out var saved));
        Assert.Equal(expected, saved.Text);
    }

    [Theory]
    [InlineData("dialogue", Auto)]
    [InlineData("name", "{#quick_page}Q")]
    [InlineData("script", "{#quick_page}Б")]
    [InlineData("menu", "А")]
    [InlineData("menu", "Q")]
    [InlineData("ui", "{#quick_page}A")]
    [InlineData("ui", "{#quick_page}B")]
    [InlineData("ui", "{#auto_page}Б")]
    [InlineData("ui", "{#auto_page}a")]
    [InlineData("ui", "{#auto_page}A label")]
    [InlineData("ui", "{#auto_page}A[n]")]
    [InlineData("ui", "{#Auto_page}A")]
    public void DoesNotGeneralizeToOtherStringsOrKinds(string kind, string text)
    {
        var cache = new TranslationCache(FilePath, Store());
        Assert.False(cache.TryGetEntry("auto", "zh-CN", kind, Scope, text, out _));
        Assert.False(cache.TryGetEntry("auto", "zh-CN", "menu", "label:start", Auto, out _));
        Assert.False(cache.TryGetEntry("auto", "zh-CN", "ui", RenPyNativeLanguageContext.Scope("fr", ""), Auto, out _));
        Assert.False(cache.TryGetEntry("auto", "zh-CN", "ui", RenPyNativeLanguageContext.Prefix + "!", Auto, out _));
        Assert.False(new TranslationCache(FilePath).TryGetEntry("auto", "zh-CN", "menu", Scope, Auto, out _));
        Assert.Equal(0, cache.Count);
    }

    [Theory]
    [InlineData("en", "zh-CN", Auto)]
    [InlineData("ru", "zh-CN", "{#auto_page}A")]
    [InlineData("auto", "fr", Auto)]
    [InlineData("fr", "zh-TW", "{#quick_page}Q")]
    public void HonorsTheLanguagePair(string source, string target, string text) =>
        Assert.False(new TranslationCache(FilePath, Store(source, target)).TryGetEntry(
            source, target, "ui", Scope, text, out _));

    [Fact]
    public void HistoricalDraftCannotUndoTheRepairAndReviewedMemoryWins()
    {
        var prior = GameLibrary.IsolatedRoot.Value;
        GameLibrary.IsolatedRoot.Value = Path.Combine(root.FullName, "library");
        try
        {
            var sample = root.CreateSubdirectory("fixture");
            var game = sample.CreateSubdirectory("game");
            var exe = Path.Combine(sample.FullName, "test.exe");
            File.WriteAllText(exe, "fixture");
            var library = new GameLibrary(new GameInfo(GameEngineKind.RenPy, exe, sample.FullName, game.FullName, "test"), default);
            Directory.CreateDirectory(library.Data);
            var path = Path.Combine(library.Data, "memory-" + GameLibrary.Hash("auto\u001ezh-CN\u001e") + ".json");
            var draft = TranslationCache.Key("auto", "zh-CN", "menu", Scope, Auto);
            var manual = TranslationCache.Key("auto", "zh-CN", "ui", Scope, Auto);
            var entries = new Dictionary<string, string> { [draft] = Wrong, [manual] = "{#auto_page}自动" };
            var qualities = new Dictionary<string, TranslationResultQuality>
                { [draft] = TranslationResultQuality.MachineDraft, [manual] = TranslationResultQuality.Curated };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 1, entries, qualities });
            File.WriteAllBytes(path, bytes);
            var cache = TranslationCache.OpenLibrary(library, "auto", "zh-CN", default);
            Assert.True(cache.TryGetEntry("auto", "zh-CN", "menu", Scope, Auto, out var tab));
            Assert.Equal("{#auto_page}自", tab.Text);
            Assert.True(cache.TryGetEntry("auto", "zh-CN", "ui", Scope, Auto, out var reviewed));
            Assert.Equal("{#auto_page}自动", reviewed.Text);
            Assert.Equal(TranslationResultQuality.Curated, reviewed.Quality);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { GameLibrary.IsolatedRoot.Value = prior; }
    }

    [Fact]
    public async Task OnlyTheKnownMachineTransliterationIsBackedUpAndRepaired()
    {
        var entries = new Dictionary<string, string>();
        var qualities = new Dictionary<string, TranslationResultQuality>();
        void Add(string kind, string context, string value, TranslationResultQuality quality)
        {
            var key = TranslationCache.Key("auto", "zh-CN", kind, context, Auto);
            entries.Add(key, value);
            qualities.Add(key, quality);
        }
        Add("menu", Scope, Wrong, TranslationResultQuality.MachineDraft);
        Add("ui", Scope, Wrong, TranslationResultQuality.Curated);
        Add("ui", RenPyNativeLanguageContext.Scope("ru", Screen), Wrong, TranslationResultQuality.CodexFinal);
        Add("menu", RenPyNativeLanguageContext.Scope("ru", ""), "{#auto_page}自动", TranslationResultQuality.MachineDraft);
        Add("menu", RenPyNativeLanguageContext.Scope("fr", ""), Wrong, TranslationResultQuality.MachineDraft);
        Add("dialogue", Scope, Wrong, TranslationResultQuality.MachineDraft);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 1, entries, qualities });
        File.WriteAllBytes(FilePath, bytes);
        var cache = new TranslationCache(FilePath, Store());
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(root.FullName, "language-repairs"), "*.backup"));
        Assert.Equal(bytes, File.ReadAllBytes(backup));
        Assert.True(cache.TryGetEntry("auto", "zh-CN", "menu", Scope, Auto, out var fixedTab));
        Assert.Equal("{#auto_page}自", fixedTab.Text);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(FilePath, Store());
        Assert.Equal(0, reopened.RejectedDraftErrorCount);
        foreach (var (key, value) in entries)
        {
            var p = key.Split('\u001e');
            Assert.True(reopened.TryGetEntry(p[0], p[1], p[2], p[3], p[4], out var hit));
            if (p[2] == "menu" && p[3] == Scope) Assert.Equal(fixedTab.Text, hit.Text);
            else Assert.Equal(value, hit.Text);
        }
    }
}
