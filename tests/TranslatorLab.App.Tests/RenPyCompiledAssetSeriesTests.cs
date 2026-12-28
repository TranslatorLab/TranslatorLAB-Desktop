using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledAssetSeriesTests
{
    private const string Source = "game/chapters/chapter01.rpyc";
    private static CatalogEntry Row(string text, int id, string file = Source) =>
        new("ui", text, "compiled:" + file.Split('/', '\\', '!')[^1], file, $"pickle@0x{id:X}");

    [Theory]
    [InlineData(Source, "01station_54", "01station_55", "01station_103")]
    [InlineData(Source, "01station_hall01", "01station_hall02", "01station_hall03")]
    [InlineData("game/archive.rpa!chapter04.rpyc", "ch04_coast02_64-13", "ch04_coast02_64-14", "ch04_coast02_65-03")]
    [InlineData("game/v01.rpyc", "v01-a001", "v01-a002", "v01-a003")]
    public async Task ReloadRemovesOnlyUnboundSeriesFromTheSameSource(string file,
        string first, string second, string third)
    {
        var example = Row(first, 1, file);
        CatalogEntry[] preserve = [
            example with { Kind = "menu" }, example with { Kind = "name" },
            example with { Kind = "dialogue" }, example with { Kind = "script" },
            example with { StoryChapter = 2, Node = "pickle@0x5" }, example with { StorySequence = 3 },
            example with { Context = "compiled-marked" },
            example with { Context = "compiled-literal:sample.rpyc:text" },
            example with { Context = "translate:strings" },
            example with { Node = "pickle@0x1/literal:1" },
            example with { Node = "line:1" },
            example with { Source = "game/second.rpa!" + file.Split('/', '!')[^1] }];
        CatalogEntry[] rows = [example, Row(second, 2, file), Row(third, 3, file), .. preserve];
        var root = Directory.CreateTempSubdirectory("renpy-asset-");
        try
        {
            var path = Path.Combine(root.FullName, "catalog.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries = rows },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(path, bytes);
            var loaded = await new GameTextCatalogScanner().LoadCatalogAsync(path);
            Assert.Equal(preserve.Length, loaded.Count);
            foreach (var entry in preserve) Assert.Contains(entry, loaded);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RepetitionAcrossLocationsAndUnrelatedFramesDoNotProveASeries()
    {
        CatalogEntry[] rows = [
            Row("01forest_21", 1), Row("01forest_21", 2), Row("01forest_22", 3),
            Row("01forest_23", 4, "game/second.rpa!chapter01.rpyc"),
            Row("01forest_23", 5) with { Kind = "menu" },
            Row("01forest_23", 6) with { Context = "compiled-marked" },
            Row("01forest_23", 7) with { Node = "pickle@0x7/literal:1" },
            Row("01market_12", 8), Row("01market_22", 9), Row("01market_32", 10),
            Row("01road_20", 11), Row("v01-a001", 12), Row("ch05_market01_11-20", 13)];
        Assert.Equal(rows, RenPyCompiledMetadata.WithoutAssetSeries(rows));
    }

    [Theory]
    [InlineData("game/tl/english/chapter01.rpyc", "01city_")]
    [InlineData(@"game\scripts.rpa!tl/english\chapter01.rpyc", "01city_")]
    [InlineData("game/screens.rpyc", "01city_")]
    [InlineData("game/phone.rpyc", "01friend_")]
    [InlineData(Source, "01user_")]
    [InlineData(Source, "01account_")]
    [InlineData(Source, "01profile_")]
    [InlineData(Source, "@player_")]
    [InlineData(Source, "Chapter ")]
    [InlineData(Source, "02other_")]
    public void PreservesTranslatedFilesAccountsAndUnrelatedIdentifiers(string file, string prefix)
    {
        var rows = Enumerable.Range(10, 5).Select(i => Row(prefix + i, i, file)).ToArray();
        Assert.Equal(rows, RenPyCompiledMetadata.WithoutAssetSeries(rows));
    }

    [Fact]
    public void OnlyKnownBareKeyConstantsAreMetadata()
    {
        var key = Row("K_PAGEUP", 1);
        CatalogEntry[] keep = [
            Row("K_PLAYER", 2), Row("Press K_PAGEUP", 3), Row("K_ESCAPE", 4, "game/tl/en/screen.rpyc"),
            key with { Node = "pickle@0x1/literal:1" }, key with { Kind = "menu" },
            key with { Context = "compiled-literal:chapter01.rpyc:label" }];
        CatalogEntry[] rows = [key, Row("K_RETURN", 5), ..keep];
        Assert.Equal(keep, RenPyCompiledMetadata.WithoutAssetSeries(rows));
    }

    [Fact]
    public void FreshScanFindsQuotedAnimationReferencesButKeepsAQuotedKeyLabel()
    {
        var root = Directory.CreateTempSubdirectory("renpy-animation-");
        try
        {
            var game = root.CreateSubdirectory("game");
            using (var output = File.Create(Path.Combine(game.FullName, "chapter01.rpyc")))
            using (var zip = new ZLibStream(output, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(zip))
            {
                writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
                foreach (var item in new[] { "01market_54", "01market_55", "01market_56",
                    "\"ch01_river02_33-01\"", "\"ch01_river02_33-02\"", "\"ch01_river02_33-03\"",
                    "K_PAGEUP", "\"K_PAGEUP\"", "01market_01 is ready." })
                {
                    var bytes = Encoding.UTF8.GetBytes(item);
                    writer.Write((byte)'X');
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                }
                writer.Write(new byte[] { (byte)'e', (byte)'.' });
            }
            File.WriteAllText(Path.Combine(game.FullName, "screen.rpy"),
                "screen hallway():\n    text \"01market_54\"\n");
            var rows = new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Contains(rows, e => e.Text == "01market_54" && e.Source.EndsWith("screen.rpy"));
            Assert.Contains(rows, e => e.Text == "01market_01 is ready.");
            Assert.DoesNotContain(rows, e => e.Source.EndsWith(".rpyc") && e.Text != "01market_01 is ready."
                && e.Text != "K_PAGEUP");
            Assert.EndsWith("/literal:1", Assert.Single(rows, e => e.Text == "K_PAGEUP").Node);
        }
        finally { root.Delete(true); }
    }
}
