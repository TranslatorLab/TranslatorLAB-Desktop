using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledBareFormatTests : IDisposable
{
    private const string ActionList = "[Language(None), Return()]";
    private const string Silence = "<silence 0.9>";
    private const string Layout = "{{b}}{{color=#ba7C91}}{}{{/color}}{{/b}}  {}";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bare-renpy-");
    public void Dispose() => _root.Delete(true);

    private static CatalogEntry ActionRow() => new("script", ActionList, "compiled:picker.rpyc",
        "game/picker.rpyc", "pickle@0xF01");
    private static CatalogEntry Literal(string text) => new("ui", text, "compiled-literal:story.rpyc:",
        "game/scripts.rpa!chapters/story.rpyc", "pickle@0x57A/literal:2");

    [Theory]
    [InlineData(Silence)]
    [InlineData("<silence 2>")]
    [InlineData("<silence .5>")]
    [InlineData(Layout)]
    public void OnlyEmptyLiteralFieldsAreMetadata(string text)
    {
        var row = Literal(text);
        Assert.True(RenPyCompiledMetadata.IsControl(row));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Context = row.Context + "caption" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Context = row.Context + "title" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Context = "compiled:story.rpyc" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Node = "pickle@0x57A" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Node = "pickle@0x57A/literal:0" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "script" }));
    }

    [Theory]
    [InlineData("Wait " + Silence)]
    [InlineData("<silence now>")]
    [InlineData("<silence -1>")]
    [InlineData("<silence .>")]
    [InlineData("<silence .5s>")]
    [InlineData("<silence 0.9> seconds")]
    [InlineData("{{b}}{{color=#abba00}}Name {}{{/color}}{{/b}}  {}")]
    [InlineData("{{b}}{{color=#ab4}}{}{{/color}}{{/b}}  {}")]
    [InlineData(Layout + " points")]
    [InlineData("{} likes")]
    public void AmbiguousAndVisibleTextIsRetained(string text) =>
        Assert.False(RenPyCompiledMetadata.IsControl(Literal(text)));

    [Fact]
    public void DefaultLanguageRequiresAnUnquotedScriptAction()
    {
        var row = ActionRow();
        Assert.True(RenPyCompiledMetadata.IsControl(row));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "ui" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text = "Use " + ActionList }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text = "[Language(None), Return('Hello')]" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Node = row.Node + "/literal:1" }));
        Assert.False(RenPyCompiledMetadata.IsControl(Literal(ActionList)));
    }

    [Fact]
    public async Task OldCatalogRequiresMatchingFilePositionAndNoStoryOrChoiceMetadata()
    {
        CatalogEntry[] drop = [ActionRow(), Literal(Silence), Literal(Layout)];
        var keep = new List<CatalogEntry>();
        foreach (var row in drop)
        {
            keep.AddRange([
                row with { Source = "game/another.rpyc" },
                row with { Source = "game/tl/english/" + Path.GetFileName(row.Source) },
                row with { Source = "data/Map001.json" },
                row with { Kind = "dialogue" },
                row with { Kind = "menu" },
                row with { Context = "compiled-marked" },
                row with { Context = "screen:about" },
                row with { Context = "renpy-live", Source = "LiveTranslatorData/runtime-misses.tsv" },
                row with { StorySequence = 1 },
                row with { StoryChapter = 2, StorySequence = 2 },
                row with { ChoiceMenu = 1, Node = row.Node.Replace("0x","0xA") },
                row with { ChoiceFlow = 1, Node = row.Node.Replace("0x","0xB") }
            ]);
        }
        var path = Path.Combine(_root.FullName,"catalog.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries = drop.Concat(keep) },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path,bytes);
        var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(keep.Count,rows.Count);
        Assert.All(keep,row=>Assert.Contains(row,rows));
        Assert.Equal(bytes,File.ReadAllBytes(path));
    }

    [Fact]
    public void FreshScanRetainsVisibleFieldsEvenInTheSameExpression()
    {
        var game = _root.CreateSubdirectory("game");
        using (var writer = new BinaryWriter(new ZLibStream(
            File.Create(Path.Combine(game.FullName,"story.rpyc")), CompressionLevel.Fastest)))
        {
            writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
            foreach (var expression in new[] { ActionList,
                $"register('audio', '{Silence}', title='{Silence}')",
                $"register('{Layout}', caption='{Layout}', text='Welcome home')" })
            {
                var bytes = Encoding.UTF8.GetBytes(expression);
                writer.Write((byte)'X');
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(new byte[] { (byte)'e', (byte)'.' });
        }
        var rows = new GameTextCatalogScanner().ScanDirectory(_root.FullName,GameEngineKind.RenPy);
        Assert.DoesNotContain(rows,row=>row.Text==ActionList);
        Assert.Equal("compiled-literal:story.rpyc:title",Assert.Single(rows.Where(row=>row.Text==Silence)).Context);
        Assert.Equal("compiled-literal:story.rpyc:caption",Assert.Single(rows.Where(row=>row.Text==Layout)).Context);
        Assert.Contains(rows,row=>row.Text=="Welcome home");
    }
}
