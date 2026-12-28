using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledTemplateIdTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("compiled-template-");
    public void Dispose() => _root.Delete(true);

    private static CatalogEntry Row(string field, string text, int index = 1, string source = "game/records.rpyc") =>
        new("ui", text, $"compiled-literal:{Path.GetFileName(source)}:{field}", source, $"pickle@0xA1/literal:{index}");

    private async Task<IReadOnlyList<CatalogEntry>> Reload(params CatalogEntry[] entries)
    {
        var path = Path.Combine(_root.FullName, "catalog.json");
        var original = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path, original);
        var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(original, File.ReadAllBytes(path));
        return rows;
    }

    [Fact]
    public void FreshScanDistinguishesArgumentsInsideTheSameCompiledCall()
    {
        var game = _root.CreateSubdirectory("game");
        using (var writer = new BinaryWriter(new ZLibStream(
            File.Create(Path.Combine(game.FullName, "records.rpyc")), CompressionLevel.Fastest)))
        {
            writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
            foreach (var line in new[] {
                "register(trip_id='coast-{}-{}', title='coast-{}-{}', text='Page {} of {}')",
                "register(gate_query_id='AB-{}-{:02d}', display_name='Traveler {}')",
                "register(close_key='window_state_{}', caption='Choose a seat {}')" })
            {
                var bytes = Encoding.UTF8.GetBytes(line);
                writer.Write((byte)'X');
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(new byte[] { (byte)'e', (byte)'.' });
        }
        var rows = new GameTextCatalogScanner().ScanDirectory(_root.FullName, GameEngineKind.RenPy);
        Assert.Equal("compiled-literal:records.rpyc:title", Assert.Single(rows, r => r.Text == "coast-{}-{}").Context);
        Assert.DoesNotContain(rows, r => r.Text is "window_state_{}" or "AB-{}-{:02d}");
        foreach (var text in new[] { "Page {} of {}", "Traveler {}", "Choose a seat {}" })
            Assert.Contains(rows, r => r.Text == text);
    }

    [Fact]
    public async Task LegacyCatalogNeedsAnExactLocalBindingEvenWhenTheUnboundCopyAppearsFirst()
    {
        const string file = "game/story.rpa!records.rpyc";
        var loose = Row("", "supplies-month-{}", 1, file);
        var id = Row("activity_bill_id", loose.Text, 4, file);
        var visible = Row("text", loose.Text, 5, file);
        var other = Row("", loose.Text, 6, "game/other.rpa!records.rpyc");
        var spoken = loose with { Kind = "dialogue", Context = "compiled-ast", Node = "pickle@0x70" };
        var rows = await Reload(loose, visible, id, other, spoken,
            Row("session_id", "pool-{}-{}"), Row("ledger_id", "{}-paid"),
            Row("stat_name", "{}_strength"), Row("field", "route_a_{}_time_used"),
            Row("wide_key", "door_panel_{}_state"), Row("bill_id", "{}-month-{}"),
            Row("store_query_id", "CD-{}-{:02d}"));
        Assert.Equal(3, rows.Count);
        Assert.Contains(visible, rows);
        Assert.Contains(other, rows);
        Assert.Contains(spoken, rows);
    }

    [Fact]
    public async Task AKeyShapeByItselfIsInsufficientEvidence()
    {
        var reference = Row("trip_id", "coast-{}-{}");
        CatalogEntry[] keep =
        [
            Row("", "window_state_{}"), Row("", "monthly_{}"), Row("", "swim_rank_{}"),
            Row("", "CD-{}-{:02d}"), Row("name", "{}_strength"), Row("display_name", "person-{}"),
            Row("page_id", "page-{}"), Row("session_id", "Page {} of {}"), Row("title", "{}-and-{}"),
            Row("caption", "mother-in-law-{}"), Row("text", "Page {} / {}"), Row("", "land-{}"),
            Row("field", "{}_name"), Row("stat_name", "Player {}"), Row("shortcut_key", "ctrl-{}"),
            reference with { Context = "compiled-literal:other.rpyc:trip_id" },
            reference with { Node = "pickle@0xA1" }, reference with { StorySequence = 2 },
            reference with { StoryChapter = 1 }, reference with { ChoiceMenu = 1, Node = "pickle@0xA2/literal:1" },
            reference with { Source = "game/tl/english/records.rpyc" },
            reference with { Source = "game/records.rpy" }, reference with { Kind = "menu" },
            reference with { Context = "screen:board" }, reference with { Kind = "script" }
        ];
        var rows = await Reload(keep);
        Assert.Equal(keep.Length, rows.Count);
        Assert.All(keep, entry => Assert.Contains(entry, rows));
    }
}
