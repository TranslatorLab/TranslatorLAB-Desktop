using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledControlResidueTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("renpy-controls-");
    public void Dispose() => root.Delete(true);

    private const string Comparison = "[Input2] == [expected2]";
    private const string EventKey = "phone.reply:{}:{}";
    private static readonly CatalogEntry Script = new("script", Comparison, "compiled:story.rpyc",
        "game/scene/story.rpyc", "pickle@0xA7");
    private static readonly CatalogEntry Event = new("ui", EventKey, "compiled-literal:replies.rpyc:event_id",
        "game/scripts.rpa!phone/replies.rpyc", "pickle@0x159/literal:32");

    [Fact]
    public void ReScanRejectsOnlyCodeAndEventIdNotTheSameTextInVisibleFields()
    {
        var game = root.CreateSubdirectory("game");
        using (var writer = new BinaryWriter(new ZLibStream(
            File.Create(Path.Combine(game.FullName, "replies.rpyc")), CompressionLevel.Fastest)))
        {
            writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
            foreach (var text in new[] { Comparison, $"'{Comparison}'",
                $"record_event(event_id='{EventKey}', text='{EventKey}', body='Check [Input2] now.')" })
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                writer.Write((byte)'X');
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(new byte[] { (byte)'e', (byte)'.' });
        }
        var rows = new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
        Assert.Equal("ui", Assert.Single(rows, row => row.Text == Comparison).Kind);
        Assert.Equal("compiled-literal:replies.rpyc:text", Assert.Single(rows, row => row.Text == EventKey).Context);
        Assert.Contains(rows, row => row.Text == "Check [Input2] now.");
    }

    [Fact]
    public async Task OldCatalogDropsOnlyCompilerResidueWithoutRewritingIt()
    {
        var label = Event with { Context = "compiled-literal:replies.rpyc:message" };
        var line = Script with { Kind = "dialogue", Context = "compiled-ast" };
        CatalogEntry[] entries = [Script, Script with { Context = "", Node = "pickle@0xA9" }, Event, label, line];
        var path = Path.Combine(root.FullName, "catalog.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path, bytes);
        var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(2, rows.Count);
        Assert.Contains(line, rows);
        Assert.Contains(label, rows);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void RequiresFullSyntaxAndUnambiguousCompiledProvenance()
    {
        Assert.True(RenPyCompiledMetadata.IsControl(Script));
        Assert.True(RenPyCompiledMetadata.IsControl(Script with { Text = "[Token] == [value1]" }));
        Assert.True(RenPyCompiledMetadata.IsControl(Event));
        Assert.True(RenPyCompiledMetadata.IsControl(Event with { Text = "app.notify:{}:{}" }));
        CatalogEntry[] keep = [
            Script with { Text = "Compare " + Comparison }, Script with { Text = Comparison + "?" },
            Script with { Text = "[Input] = [expected]" }, Script with { Text = "[First name] == [Last name]" },
            Script with { Node = "pickle@0xA7/literal:1" }, Script with { Context = "compiled-marked" },
            Script with { Source = "game/tl/en/story.rpyc", Context = "" },
            Script with { Source = "game/other.rpyc" }, Script with { Kind = "ui" },
            Event with { Text = "Time: {}:{}" }, Event with { Text = EventKey + " received" },
            Event with { Text = "phone.reply:{name}:{}" }, Event with { Text = "phone.reply:{}" },
            Event with { Context = "compiled-literal:replies.rpyc:body" },
            Event with { Context = "compiled-literal:other.rpyc:event_id" },
            Event with { Node = "pickle@0x159" }, Event with { Source = "game/tl/en/replies.rpyc" }
        ];
        foreach (var row in new[] { Script, Event })
        {
            Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "dialogue" }));
            Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind = "menu" }));
            Assert.False(RenPyCompiledMetadata.IsControl(row with { StorySequence = 1 }));
            Assert.False(RenPyCompiledMetadata.IsControl(row with { StoryChapter = 1 }));
            Assert.False(RenPyCompiledMetadata.IsControl(row with { Source = "game/story.rpy" }));
        }
        Assert.All(keep, row => Assert.False(RenPyCompiledMetadata.IsControl(row)));
    }
}
