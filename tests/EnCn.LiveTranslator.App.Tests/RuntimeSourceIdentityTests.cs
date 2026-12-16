using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RuntimeSourceIdentityTests
{
    [Fact]
    public void MissCatalogKeepsDialogueAndMenuExactWhileUiNumbersRemainReusable()
    {
        var root = Path.Combine(Path.GetTempPath(), "source-identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "LiveTranslatorData"));
        try
        {
            static string Row(string kind, string text) => kind + "\t"
                + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\t"
                + Convert.ToBase64String(Encoding.UTF8.GetBytes("game/story.rpy:1#say"));
            File.WriteAllLines(Path.Combine(root, "LiveTranslatorData", "runtime-misses.tsv"),
                [Row("dialogue", "I spoke to [w2] 2 times."), Row("menu", "Wait 2 days."),
                 Row("ui", "[w2] has 2 points."), Row("ui", "HP: 84 / 120")]);
            var entries = new GameTextCatalogScanner().ScanDirectory(root, GameEngineKind.RenPy);
            Assert.Single(entries.Where(entry => entry.Kind == "dialogue"));
            Assert.Single(entries.Where(entry => entry.Kind == "menu"));
            Assert.Contains(entries, entry => entry.Kind == "dialogue" && entry.Text == "I spoke to [w2] 2 times.");
            Assert.Contains(entries, entry => entry.Kind == "menu" && entry.Text == "Wait 2 days.");
            Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "[w2] has {0} points.");
            Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "HP: {0} / {1}");
            Assert.DoesNotContain(entries, entry => entry.Text.Contains("[w{", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SameNodeWithDifferentDialogueNumbersCannotBorrowObservedContext()
    {
        var store = new GameTranslationContextStore();
        static BridgeRuntimeTextObservation At(string text, string node) =>
            new(node, "dialogue", text, "", node, node, "game/story.rpy", true, "game");
        store.Observe(At("We should be careful.", "before"));
        store.Observe(At("There are 2 guards.", "current"));
        Assert.Equal("We should be careful.", store.Resolve(new("a", "dialogue", "There are 2 guards.", NodeId: "current")).Previous);
        Assert.Empty(store.Resolve(new("b", "dialogue", "There are 3 guards.", NodeId: "current")).Previous);
    }

    [Fact]
    public async Task NativeCacheRetainsOldEntryAndWritesTheNewExactSourceWithoutGuessingVariableNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "source-native-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "game");
        Directory.CreateDirectory(game);
        try
        {
            var store = new RenPyNativeTranslationStore(game, "en", "zh-CN");
            var cache = new TranslationCache(Path.Combine(root, "translations.json"), store);
            cache.Set("en", "zh-CN", "dialogue", "renpy:scene:1#say", "I spoke to [w{0}] {1} times.", "我和[w{0}]说了{1}次话。");
            Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "renpy:scene:1#say", "I spoke to [w2] 2 times.", out _));
            cache.Set("en", "zh-CN", "dialogue", "renpy:scene:1#say", "I spoke to [w2] 2 times.", "我和[w2]说了两次话。");
            await cache.SaveAsync(CancellationToken.None);
            var strings = File.ReadAllText(Path.Combine(game, "tl", store.LanguageName, "live_translator", "strings.rpy"));
            Assert.Contains("old \"I spoke to [w2] 2 times.\"", strings);
            Assert.Contains("new \"我和[w2]说了两次话。\"", strings);
            var restored = new TranslationCache(Path.Combine(root, "translations.json"), new(game, "en", "zh-CN"));
            Assert.True(restored.TryGet("en", "zh-CN", "dialogue", "renpy:scene:1#say", "I spoke to [w2] 2 times.", out var translation));
            Assert.Equal("我和[w2]说了两次话。", translation);
            Assert.True(restored.TryGet("en", "zh-CN", "dialogue", "renpy:scene:1#say", "I spoke to [w{0}] {1} times.", out _));
        }
        finally { Directory.Delete(root, true); }
    }
}
