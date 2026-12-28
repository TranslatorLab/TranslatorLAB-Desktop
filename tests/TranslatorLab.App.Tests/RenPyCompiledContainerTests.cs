using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledContainerTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("renpy-container-");
    public void Dispose() => root.Delete(true);

    private const string FileName = "act3_phone_convo.rpyc";
    private const string Message = "Will you meet [hero] at the station?";
    private const string Call = "anne_ben_new .append({\"ben\":\"" + Message + "\"})";
    private const string Choice = "anne_ben_new .append({\"choice\":\"act3_choice9\"})";
    private static CatalogEntry Row(string value, int id = 1, string kind = "script") =>
        new(kind, value, "compiled:" + FileName, "game/archive.rpa!scripts/" + FileName, $"pickle@0x{id:X}");

    private async Task<IReadOnlyList<CatalogEntry>> Reload(params CatalogEntry[] entries)
    {
        var path = Path.Combine(root.FullName, "catalog.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path, bytes);
        var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        return rows;
    }

    [Theory]
    [InlineData("maps/Town Center Day.png")]
    [InlineData("images/Room 1/Window Night.png")]
    public async Task DropsOnlyUnboundPngPaths(string path)
    {
        var module = path.StartsWith("maps/") ? "townMap.rpyc" : "variables.rpyc";
        var e = Row(path, kind: "ui") with { Source = "game/archive.rpa!scripts/" + module,
            Context = "compiled:" + module };
        CatalogEntry[] keep = [
            Row(path, kind: "ui"),
            e with { Kind = "dialogue" }, e with { Kind = "name" }, e with { Kind = "menu" },
            e with { Context = "compiled-marked" }, e with { Context = "compiled-literal:map.rpyc:text" },
            e with { Context = "translate:strings" }, e with { Node = "pickle@0xA/literal:1" },
            e with { Source = "game/archive.rpa!tl/english/" + module },
            e with { Source = "game/map.rpy", Node = "line:2" },
            e with { Node = "pickle@0xB", StoryChapter = 1 }];
        var rows = await Reload([e, .. keep]);
        Assert.Equal(keep.Length, rows.Count);
        foreach (var entry in keep) Assert.Contains(entry, rows);
    }

    [Theory]
    [InlineData("Find maps/Town Center.png")]
    [InlineData("maps/Town Center.png (preview)")]
    [InlineData("maps/../test.png")]
    [InlineData("maps/[hero] at home.png")]
    [InlineData("images/Portrait of [name].png")]
    [InlineData("https://example.test/maps/map.png")]
    [InlineData("Gallery/Portrait 1.png")]
    public void KeepsUnknownPathsAndOrdinaryProse(string value) =>
        Assert.False(RenPyCompiledMetadata.IsControl(Row(value, kind: "ui")));

    [Fact]
    public async Task ReloadExtractsOneVisibleUiKeyAndKeepsOtherRolesAndLanguages()
    {
        var script = Row(Call);
        var dialogue = Row(Message, 3, "dialogue");
        var translation = Row(Message, 4, "ui") with { Source = "game/tl/en/phone.rpy", Context = "translate:strings" };
        var rows = await Reload(script, Row(Call, 2), Row(Choice, 5), dialogue, translation);
        Assert.Equal(3, rows.Count);
        Assert.Contains(dialogue, rows);
        Assert.Contains(translation, rows);
        var body = Assert.Single(rows, e => e.Context == "compiled-chat");
        Assert.Equal("ui", body.Kind);
        Assert.Equal(Message, body.Text);
        Assert.Equal(script.Source, body.Source);
        Assert.Equal(0, body.StoryChapter);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitUiOccurrenceWinsRegardlessOfScanOrder(bool explicitFirst)
    {
        var explicitUi = new CatalogEntry("ui", Message, "screen:phone", "game/phone.rpy", "line:2");
        var another = explicitUi with { Node = "line:5" };
        var rows = explicitFirst ? await Reload(explicitUi, another, Row(Call))
            : await Reload(Row(Call), another, explicitUi);
        Assert.Equal(2, rows.Count);
        Assert.Contains(explicitUi, rows);
        Assert.Contains(another, rows);
    }

    private static void CheckAdmission(CatalogEntry prior, CatalogEntry phone)
    {
        var admission = new CatalogAdmission(renPySyntax: true);
        Assert.True(admission.Admit(prior, prior.Text));
        Assert.True(admission.Admit(phone, phone.Text));
        Assert.False(admission.Admit(phone, phone.Text));
    }

    [Theory]
    [InlineData("dialogue")]
    [InlineData("menu")]
    public async Task ExtractedPhoneBodyKeepsIndependentUiIdentityOnEveryLoad(string kind)
    {
        var prior = new CatalogEntry(kind, Message, "label:town", "game/intro.rpy", "line:4")
            { StoryChapter = 1 };
        var unmarked = Row(Message, kind: "ui") with { Context = "compiled-chat" };
        var expected = unmarked with { Node = unmarked.Node + "/marked:message" };
        foreach (var source in new[] { Row(Call), unmarked, expected })
        {
            var rows = await Reload(prior, source);
            for (int pass = 0; pass < 3; pass++)
            {
                Assert.Equal(2, rows.Count);
                var phone = Assert.Single(rows, e => e.Kind == "ui");
                Assert.Equal(expected, phone);
                CheckAdmission(prior, phone);
                rows = await Reload(rows.ToArray());
            }
        }
    }

    [Fact]
    public async Task RawAliasesOtherFilesAndTranslatedLayersAreNotPromoted()
    {
        var unmarked = Row(Message, kind: "ui") with { Context = "compiled-chat" };
        CatalogEntry[] keep = [Row(Message, kind: "ui"),
            unmarked with { Source = "game/tl/en/" + FileName },
            unmarked with { Source = "game/other.rpyc" },
            unmarked with { Node = "pickle@0x1/literal:2" },
            unmarked with { Node = "pickle@0x2", StoryChapter = 1 }];
        var loaded = await Reload(keep);
        Assert.Equal(keep.Length, loaded.Count);
        foreach (var entry in keep) Assert.Contains(entry, loaded);
        var admission = new CatalogAdmission(renPySyntax: true);
        Assert.True(admission.Admit(Row(Message, kind: "dialogue"), Message));
        Assert.False(admission.Admit(keep[0], Message));
    }

    [Theory]
    [InlineData("dialogue", "compiled:story.rpyc", "pickle@0xA")]
    [InlineData("menu", "compiled-literal:story.rpyc:title", "pickle@0xB/literal:1")]
    public async Task LooseUiAliasesCannotDisplaceAConfirmedPhoneBody(string kind, string context, string node)
    {
        var prior = new CatalogEntry(kind, Message, "label:town", "game/intro.rpy", "line:4");
        var alias = new CatalogEntry("ui", Message, context, "game/story.rpyc", node);
        var rows = await Reload(prior, alias, Row(Call), Row(Call, 2));
        for (int pass = 0; pass < 3; pass++)
        {
            Assert.Equal(3, rows.Count);
            Assert.Contains(alias, rows);
            var phone = Assert.Single(rows, e => e.Context == "compiled-chat");
            var admission = new CatalogAdmission(renPySyntax: true);
            Assert.True(admission.Admit(prior, Message));
            Assert.False(admission.Admit(alias, Message));
            Assert.True(admission.Admit(phone, Message));
            Assert.False(admission.Admit(phone, Message));
            var aliasFirst = new CatalogAdmission(renPySyntax: true);
            Assert.True(aliasFirst.Admit(alias, Message));
            Assert.False(aliasFirst.Admit(phone, Message));
            rows = await Reload(rows.ToArray());
        }
    }

    [Fact]
    public async Task OnlyHandlesTheKnownSingleLiteralMessageContract()
    {
        var example = Row(Call);
        CatalogEntry[] keep = [
            example with { Context = "compiled-marked" },
            example with { Context = "compiled-literal:story.rpyc:body" },
            example with { Node = "pickle@0xA/literal:1" },
            example with { Kind = "ui" }, example with { Kind = "menu" },
            example with { Source = "game/tl/test/" + FileName },
            example with { Source = "game/inventory.rpyc", Context = "compiled:inventory.rpyc" },
            Row(Call.Replace("new", "archive"), 2),
            Row(Call.Replace("\"ben\"", "\"url\""), 3),
            Row(Call.Replace(":\"", ":f\""), 4),
            Row(Call.Replace(Message, "{player} says hello."), 5),
            Row(Call.Replace(Message, "One\\ntwo"), 6),
            Row(Call.Replace("})", ",\"metadata\":\"hidden\"})"), 7),
            Row(Choice.Replace("act3", "act5"), 8),
            Row(Choice.Replace("act3_choice9", "Go home"), 9),
            Row(Call + " or other()", 10)];
        var rows = await Reload(keep);
        Assert.Equal(keep.Length, rows.Count);
        foreach (var entry in keep) Assert.Contains(entry, rows);
    }

    [Fact]
    public void FreshScanPreservesLiteralLabelsAndExtractsMessagesWithoutExecutingScript()
    {
        var game = root.CreateSubdirectory("game");
        const string second = "We can leave now.";
        void Write(string filename, params string[] values)
        {
            using var file = File.Create(Path.Combine(game.FullName, filename));
            using var zip = new ZLibStream(file, CompressionLevel.Fastest);
            using var writer = new BinaryWriter(zip);
            writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
            foreach (var text in values)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                writer.Write((byte)'X');
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(new byte[] { (byte)'e', (byte)'.' });
        }
        Write(FileName, Call, Choice, "anne_ben_dialogue .append({\"hubby\":\"" + second + "\"})",
            "maps/Hidden area.png", "\"maps/Visible label.png\"");
        Write("townMap.rpyc", "\"maps/Town Night.png\"", "\"Return to town\"");
        Write("variables.rpyc", "\"images/Blank area.png\"");
        var rows = new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
        var phone = Assert.Single(rows, row => row.Kind == "ui" && row.Text == Message);
        Assert.EndsWith("/marked:message", phone.Node);
        CheckAdmission(Row(Message, kind: "dialogue"), phone);
        CheckAdmission(Row(Message, kind: "menu"), phone);
        Assert.Contains(rows, row => row.Kind == "ui" && row.Text == second);
        Assert.Contains(rows, row => row.Text == "maps/Visible label.png");
        Assert.Contains(rows, row => row.Text == "Return to town");
        Assert.DoesNotContain(rows, row => row.Text.Contains(".append(")
            || row.Text is "maps/Hidden area.png" or "maps/Town Night.png" or "images/Blank area.png");
    }
}
