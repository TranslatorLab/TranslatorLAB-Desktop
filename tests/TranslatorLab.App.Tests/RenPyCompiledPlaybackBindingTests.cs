using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledPlaybackBindingTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("renpy-playback-");
    public void Dispose() => root.Delete(true);

    private const string Story = "game/chapter.rpyc";
    private const string Screens = "game/screens.rpyc";
    private const string Clip = "music/test/ title_track2.ogg";
    private const string Lookup = "panel.item[\"icon\"]";
    private const string Play = "play music2 \"" + Clip + "\" volume 1 loop";

    private static CatalogEntry Row(int offset, string text, string kind = "ui", string source = Story) =>
        new(kind, text, "compiled:" + Path.GetFileName(source), source, $"pickle@0x{offset:X}");

    private async Task<IReadOnlyList<CatalogEntry>> Reload(params CatalogEntry[] entries)
    {
        var path = Path.Combine(root.FullName, "catalog.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path, bytes);
        var result = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        return result;
    }

    [Fact]
    public async Task PairsOnlyBareArgumentsInTheSameFileRegardlessOfCatalogSortOrder()
    {
        const string archive = "game/chapter.rpa!scene.rpyc";
        var first = Row(30, "movie");
        CatalogEntry[] keep = [
            first with { Kind = "menu" }, first with { Kind = "dialogue" },
            first with { Context = "compiled-ast" }, first with { Context = "compiled-marked" },
            first with { Context = "compiled-literal:chapter.rpyc:text" },
            first with { Context = "translate:strings" }, first with { Node = "line:12" },
            first with { Node = "pickle@0x22/literal:1" }, first with { StoryChapter = 2 },
            first with { StorySequence = 1 }, first with { ChoiceMenu = 5, Node = "pickle@0x20" },
            Row(45, "movie", source: "game/other/chapter.rpyc"),
            Row(50, Clip, source: "game/other/scene.rpyc"),
            Row(95, Clip, source: archive) with { Context = "compiled-marked" }];
        var rows = await Reload([Row(140, "movie"), first, Row(100, "stop movie", "script"),
            Row(1, "stop movie", "script"), Row(90, Clip, source: archive),
            Row(120, "music2", source: archive), Row(1, Play, "script", archive), .. keep]);
        Assert.Equal(keep.Length, rows.Count);
        Assert.All(keep, row => Assert.Contains(row, rows));
    }

    [Fact]
    public async Task KeepsUnmatchedAndAmbiguousChannelsAndPaths()
    {
        const string translated = "game/tl/english/chapter.rpyc";
        CatalogEntry[] keep = [
            Row(60, "movie"), Row(120, "movie"), Row(400, "asound"), Row(80, "voice1"),
            Row(75, "sound1"), Row(110, "music1"), Row(70, "music2"),
            Row(80, Clip), Row(100, Clip), Row(70, "ambient", source: translated),
            Row(70, "voice2"), Row(90, "voice2")];
        var rows = await Reload([Row(1, "stop movie", "script"), Row(2, "stop asound", "script"),
            Row(90, "stop voice1", "script"), Row(3, "stop sound1", "script") with { Context = "compiled-ast" },
            Row(4, "play music1 \"Visible text\"", "script"),
            Row(5, Play, "script"), Row(10, "stop music2", "script"),
            Row(6, "stop ambient", "script", translated),
            Row(7, "stop voice2", "script"), Row(7, "stop voice2", "script"), .. keep]);
        Assert.All(keep, row => Assert.Contains(row, rows));
    }

    [Fact]
    public async Task OnlyUnboundDoubleQuotedLookupsInBaseScreensAreControlKeys()
    {
        var sample = Row(1, Lookup, source: Screens);
        CatalogEntry[] keep = [
            sample with { Kind = "dialogue" }, sample with { Kind = "menu" },
            sample with { Context = "compiled-ast" }, sample with { Context = "compiled-marked" },
            sample with { Node = "pickle@0x2/literal:1" }, sample with { Node = "line:1" },
            sample with { Context = "compiled-literal:screens.rpyc:text" },
            sample with { StoryChapter = 1 }, sample with { StorySequence = 1 },
            sample with { ChoiceFlow = 2, Node = "pickle@0x5" },
            sample with { Source = "game/tl/english/screens.rpyc" },
            sample with { Source = "game/screens.rpy" }, Row(2, Lookup),
            sample with { Text = "Look at " + Lookup }, sample with { Text = "item[key]" },
            sample with { Text = "item[\"Use this\"]" }, sample with { Text = "item['icon']" }];
        var rows = await Reload([sample, Row(3, "item[\"title\"]", source: Screens), .. keep]);
        Assert.Equal(keep.Length, rows.Count);
        Assert.All(keep, row => Assert.Contains(row, rows));
    }

    private void WriteScreen(params string[] strings)
    {
        var game = root.CreateSubdirectory("game");
        using (var writer = new BinaryWriter(new ZLibStream(
            File.Create(Path.Combine(game.FullName, "screens.rpyc")), CompressionLevel.Fastest)))
        {
            writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
            foreach (var text in strings)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                writer.Write((byte)'X');
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(new byte[] { (byte)'e', (byte)'.' });
        }
    }

    [Fact]
    public void RescanPairsChannelAndAssetButPreservesVisibleAndAmbiguousStrings()
    {
        var scanner = new GameTextCatalogScanner();
        WriteScreen("stop movie", "\"movie\"", Play, $"\"{Clip}\"", "\"music2\"",
            "stop asound", "\"asound\"", "\"asound\"", Lookup, $"'{Lookup}'",
            "record(text='movie', body='Keep this label.')");
        var rows = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
        Assert.Equal("compiled-literal:screens.rpyc:text", Assert.Single(rows, row => row.Text == "movie").Context);
        Assert.Equal(2, rows.Count(row => row.Text == "asound"));
        Assert.DoesNotContain(rows, row => row.Text is Clip or "music2" or "stop movie" or Play);
        Assert.EndsWith("/literal:1", Assert.Single(rows, row => row.Text == Lookup).Node);
        Assert.Contains(rows, row => row.Text == "Keep this label.");

        WriteScreen("\"movie\"", $"\"{Clip}\"", "\"music2\"");
        var unpaired = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
        Assert.Contains(unpaired, row => row.Text == "movie");
        Assert.Contains(unpaired, row => row.Text == Clip);
        Assert.Contains(unpaired, row => row.Text == "music2");
    }
}
