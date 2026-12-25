using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyColorLiteralTests
{
    private static CatalogEntry Compiled(string text, string field = "who_color") =>
        new("ui", text, $"compiled-literal:screen.rpyc:{field}", "game/chapter.rpa!screen.rpyc",
            "pickle@0x192/literal:2");

    [Theory]
    [InlineData("#AbC")]
    [InlineData("#1baF")]
    [InlineData("#9FE0A8")]
    [InlineData("#9195a899")]
    public void RejectsOnlyWholeColorValuesInUnboundFields(string color)
    {
        var item = Compiled(color);
        Assert.True(RenPyCompiledMetadata.IsControl(item));
        Assert.True(RenPyCompiledMetadata.IsControl(Compiled(color, "custom_tint")));
        Assert.False(RenPyCompiledMetadata.IsControl(Compiled(color, "title")));
        Assert.False(RenPyCompiledMetadata.IsControl(item with { Kind = "menu" }));
        Assert.False(RenPyCompiledMetadata.IsControl(item with { Kind = "dialogue" }));
        Assert.False(RenPyCompiledMetadata.IsControl(item with { Context = "compiled-marked" }));
        Assert.False(RenPyCompiledMetadata.IsControl(item with { Source = "www/data/Map001.json" }));
    }

    [Theory]
    [InlineData("#1")]
    [InlineData("#1 Player")]
    [InlineData("#GameDay")]
    [InlineData("#abcde")]
    [InlineData("#abcdeFG")]
    [InlineData("9FE0A8")]
    [InlineData("Use #9FE0A8 for the title")]
    [InlineData("{color=#9FE0A8}Start{/color}")]
    public void PreservesPlayerFacingText(string text)
    {
        Assert.False(RenPyCompiledMetadata.IsColorLiteral("ui", text));
        Assert.False(RenPyCompiledMetadata.IsControl(Compiled(text)));
    }

    [Theory]
    [InlineData("script", "[Language(_lin), Return()]")]
    [InlineData("ui", "[Language(lang),Return()]")]
    public void OnlyUnboundLanguageActionListsAreMetadata(string kind, string text)
    {
        var row = new CatalogEntry(kind, text, "compiled:menu.rpyc", "game/archive.rpa!menu.rpyc", "pickle@0xF06");
        Assert.True(RenPyCompiledMetadata.IsUnboundExpression(kind, text));
        Assert.True(RenPyCompiledMetadata.IsControl(row));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "menu" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "dialogue" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Context = "compiled-marked" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text = "Select " + text }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text = "[Language] Return" }));
    }

    [Theory]
    [InlineData("game/archive.rpa!tl/english/common.rpyc")]
    [InlineData("game/tl/en/common.rpy")]
    public void UnpackingDiagnosticIsSpecificToTheEnginesCommonStrings(string source)
    {
        var row = new CatalogEntry("ui", "While unpacking {}, unknown type {}.", "translate:strings", source, "line:946");
        Assert.True(RenPyCompiledMetadata.IsControl(row));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "dialogue" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "menu" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Context = "translate:scene_a" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Source = "game/tl/english/story.rpyc" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Source = "game/common.rpyc" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text = "While unpacking {}, I found {}." }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text = "Return" }));
    }

    [Fact]
    public async Task ExcludesRenPyHistoryBeforeTemplateCreationAndFiltersOlderCatalogs()
    {
        var root = Directory.CreateTempSubdirectory("renpy-colors-");
        try
        {
            var game = root.CreateSubdirectory("game");
            var data = root.CreateSubdirectory("LiveTranslatorData");
            const string colored = "{color=#9FE0A8}Continue{/color}";
            static string Miss(string text, string location) =>
                "ui\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\t" + location;
            var history = Path.Combine(data.FullName, "runtime-misses.tsv");
            var lines = new[] { Miss("#9FE0A8", "game/map.rpy:42"), Miss("#abcd", ""),
                Miss(colored, "renpy-live"), Miss("#1 Player", "renpy-live") };
            File.WriteAllLines(history, lines);
            File.WriteAllText(Path.Combine(game.FullName, "screen.rpy"),
                "screen sample():\n    text \"#9195a899\"\n    text \"Color #9FE0A8\"\n");
            var scanner = new GameTextCatalogScanner();
            var rows = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Contains(rows, r => r.Text == colored);
            Assert.Contains(rows, r => r.Text == "#1 Player");
            Assert.Contains(rows, r => r.Text == "Color #9FE0A8");
            Assert.DoesNotContain(rows, r => r.Text is "#9FE0A8" or "#abcd" or "#9195a899");
            Assert.DoesNotContain(rows, r => r.Node.StartsWith("runtime-template:") &&
                r.Context == "game/map.rpy:42");
            Assert.Equal(lines, File.ReadAllLines(history));
            Assert.Contains(GameTextCatalogScanner.ReadRuntimeMisses(root.FullName, engine: GameEngineKind.RpgMakerMz),
                r => r.Text == "#abcd");
            Assert.DoesNotContain(GameTextCatalogScanner.ReadRuntimeMisses(root.FullName),
                r => r.Text == "#9FE0A8");

            var old = Path.Combine(root.FullName, "old.json");
            var entries = new[] { Compiled("#9FE0A8"), Compiled(colored),
                new CatalogEntry("ui", "#ABC", "renpy-visible-text", "LiveTranslatorData/runtime-misses.tsv", "line:1") };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(old, bytes);
            Assert.Equal(colored, Assert.Single(await scanner.LoadCatalogAsync(old)).Text);
            Assert.Equal(bytes, File.ReadAllBytes(old));
        }
        finally { root.Delete(true); }
    }
}
