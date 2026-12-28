using System.Text.Json;
using TranslatorLab.Adapters;

namespace TranslatorLab.App.Tests;

public sealed class RenPyPageNumberLabelTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("renpy-page-");
    private const string Screen = "compiled-literal:screens.rpyc:";
    public void Dispose() => root.Delete(true);

    private RenPyNativeTranslationStore Store(string source, string target) =>
        new(root.CreateSubdirectory("game").FullName, source, target, "translated", sourceLayerResolved: true);

    [Theory]
    [InlineData("auto", "zh-CN", "{} page", "第 {} 页")]
    [InlineData("auto", "zh-TW", "{} page", "第 {} 頁")]
    [InlineData("en", "zh-CN", "{} Page", "第 {} 页")]
    [InlineData("en", "zh-TW", "{} PAGE", "第 {} 頁")]
    [InlineData("en", "zh-TW", "Page {}", "第 {} 頁")]
    [InlineData("es", "zh-TW", "Página {}", "第 {} 頁")]
    public async Task CatalogLabelIsEligibleAndPersistsWithoutAProvider(
        string source, string target, string label, string expected)
    {
        var entry = new CatalogEntry("ui", label, Screen, "game/archive.rpa!screens/screens.rpyc",
            "pickle@0x1A/literal:1");
        var path = Path.Combine(root.FullName, "catalog.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries = new[] { entry } },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var row = Assert.Single(await new GameTextCatalogScanner().LoadCatalogAsync(path));
        Assert.True(new CatalogAdmission(true, false).Admit(row, row.Text));
        var file = Path.Combine(root.FullName, "translations.json");
        var store = Store(source, target);
        var cache = new TranslationCache(file, store);
        var scope = RenPyNativeLanguageContext.Scope("", "");
        Assert.True(TranslationRuntime.CacheSatisfiesProvider(cache, TranslationResultQuality.MachineDraft,
            source, target, row.Kind, scope, row.Text));
        Assert.True(cache.TryGetEntry(source, target, "ui", scope, label, out var hit));
        Assert.Equal(expected, hit.Text);
        Assert.Equal("{}", Assert.Single(RenPyTextProtector.Protect(row.Text, renPySyntax: true).Tokens.Values));
        Assert.True(CreatorReview.Safe(row.Text, hit.Text));
        await cache.SavePendingAsync(default);
        Assert.Contains(expected, File.ReadAllText(Path.Combine(store.ManagedDirectory, "strings.rpy")));
        var reopened = new TranslationCache(file, Store(source, target));
        Assert.Equal(1, reopened.Count);
        Assert.True(reopened.TryGetEntry(source, target, row.Kind, scope, row.Text, out var saved));
        Assert.Equal(expected, saved.Text);
    }

    [Theory]
    [InlineData("zh-CN", "页码 {}")]
    [InlineData("zh-TW", "頁碼 {}")]
    public async Task HumanPageLabelsTakePrecedence(string target, string reviewed)
    {
        var file = Path.Combine(root.FullName, "translations.json");
        var cache = new TranslationCache(file, Store("auto", target));
        Assert.True(cache.Publish("auto", target, "ui", Screen, "{} page", reviewed,
            TranslationResultQuality.Curated, false).CandidateAccepted);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(file, Store("auto", target));
        Assert.True(reopened.TryGetEntry("auto", target, "ui", Screen, "{} page", out var hit));
        Assert.Equal(reviewed, hit.Text);
        Assert.Equal(TranslationResultQuality.Curated, hit.Quality);
    }

    [Theory]
    [InlineData("en", "zh-CN", "dialogue", "{} page")]
    [InlineData("auto", "zh-TW", "menu", "{} page")]
    [InlineData("auto", "zh-CN", "script", "{} page")]
    [InlineData("auto", "zh-TW", "ui", "Save slot {}")]
    [InlineData("es", "zh-CN", "ui", "{} page")]
    [InlineData("en", "zh-TW", "ui", "Página {}")]
    [InlineData("en", "fr", "ui", "{} page")]
    [InlineData("en", "zh-TW", "ui", "{} pages")]
    [InlineData("en", "zh-CN", "ui", "{} page {}")]
    [InlineData("en", "zh-CN", "ui", "{} page.format(n)")]
    [InlineData("en", "zh-CN", "ui", "Go to {} page")]
    [InlineData("en", "zh-TW", "ui", "{0} page")]
    [InlineData("en", "zh-CN", "ui", "{{}} page")]
    public void OnlyAppliesToExactUiTemplates(string source, string target, string kind, string text)
    {
        var cache = new TranslationCache(Path.Combine(root.FullName, "test.json"), Store(source, target));
        Assert.False(cache.TryGetEntry(source, target, kind, Screen, text, out _));
        Assert.False(cache.TryGetEntry(source, target, "ui",
            RenPyNativeLanguageContext.Scope("fr", Screen), "{} page", out _));
        Assert.Equal(0, cache.Count);
    }

    [Theory]
    [InlineData("页")]
    [InlineData("第 {0} 页")]
    [InlineData("第 {{}} 頁")]
    [InlineData("第 {} 頁{}")]
    [InlineData("第 {} 页[n]")]
    public void RejectsModifiedPlaceholders(string translated) =>
        Assert.False(RenPyTextProtector.HasSameRenPyControls("{} page", translated));
}
