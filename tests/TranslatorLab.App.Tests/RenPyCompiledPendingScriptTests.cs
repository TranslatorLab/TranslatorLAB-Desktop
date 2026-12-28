using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledPendingScriptTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("renpy-actions-");
    public void Dispose() => root.Delete(true);

    private const string FileName = "act2_phone_convo.rpyc";
    private static CatalogEntry Script(string value) =>
        new("script", value, "compiled:" + FileName, "game/main.rpa!scripts/" + FileName, "pickle@0xB2");

    private async Task<IReadOnlyList<CatalogEntry>> Load(params CatalogEntry[] entries)
    {
        var path = Path.Combine(root.FullName, "catalog.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path, bytes);
        var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        return rows;
    }

    private IReadOnlyList<CatalogEntry> Scan(params string[] values)
    {
        var fresh = root.CreateSubdirectory("fresh");
        var game = fresh.CreateSubdirectory("game");
        using (var writer = new BinaryWriter(new ZLibStream(
            File.Create(Path.Combine(game.FullName, FileName)), CompressionLevel.Fastest)))
        {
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
        return new GameTextCatalogScanner().ScanDirectory(fresh.FullName, GameEngineKind.RenPy);
    }

    [Theory]
    [InlineData("Jump (\"route_1\")")]
    [InlineData("Jump('Route_2')")]
    [InlineData("stop ambient4")]
    [InlineData("stop ambient1 fadeout 15.0")]
    [InlineData("stop ambience fadeout 1.0")]
    [InlineData("play ambience forest_loop fadein 2.0")]
    [InlineData("play ambient1\"audio/demo.mp3\"")]
    [InlineData("play ambient1\"audio/demo.mp3\" volume 0.5")]
    [InlineData("play ambient5 \"audio/demo.mp3\" volume 1.")]
    public void DropsOnlyCompleteUnboundActions(string text)
    {
        var action = Script(text);
        Assert.True(RenPyCompiledMetadata.IsControl(action));
        Assert.True(RenPyCompiledMetadata.IsUnboundScriptCode(text));
        var archiveRoot = action with { Context = "compiled:main.rpa!story.rpyc", Source = "game/main.rpa!story.rpyc" };
        Assert.True(RenPyCompiledMetadata.IsControl(archiveRoot));
        Assert.False(RenPyCompiledMetadata.IsControl(archiveRoot with { Source = "game/other.rpa!story.rpyc" }));
        Assert.False(RenPyCompiledMetadata.IsControl(archiveRoot with { Source = "game/tl/en/main.rpa!story.rpyc" }));
        foreach (var kind in new[] { "ui", "dialogue", "menu", "name", "text" })
            Assert.False(RenPyCompiledMetadata.IsControl(action with { Kind = kind }));
        Assert.False(RenPyCompiledMetadata.IsControl(action with { Context = "compiled-marked" }));
        Assert.False(RenPyCompiledMetadata.IsControl(action with { Context = "compiled-literal:script.rpyc:text" }));
        Assert.False(RenPyCompiledMetadata.IsControl(action with { Source = "game/main.rpa!tl/en/" + FileName }));
        Assert.False(RenPyCompiledMetadata.IsControl(action with { Node = "pickle@0xB2/literal:1" }));
        Assert.False(RenPyCompiledMetadata.IsControl(action with { StoryChapter = 2 }));
        Assert.False(RenPyCompiledMetadata.IsControl(action with { StorySequence = 1 }));
    }

    [Theory]
    [InlineData("Jump (\"Over here\")")]
    [InlineData("Jump (\"route_1\") now!")]
    [InlineData("Jump (name)")]
    [InlineData("Jump ('route_1', 'Ready?')")]
    [InlineData("stop ambient music")]
    [InlineData("stop ambient1 for now")]
    [InlineData("stop ambience")]
    [InlineData("play ambience forest")]
    [InlineData("play ambience forest fadein 2.0 now")]
    [InlineData("play ambience get_sound() fadein 2.0")]
    [InlineData("stop here")]
    [InlineData("play ambient1\"Day and Night\"")]
    [InlineData("play ambient1\"song.mp3\" volume .")]
    [InlineData("play ambient1\"song.mp3\" to continue")]
    public void KeepsUncertainInstructionsAndPhrases(string text)
    {
        Assert.False(RenPyCompiledMetadata.IsControl(Script(text)));
        Assert.False(RenPyCompiledMetadata.IsUnboundScriptCode(text));
    }

    [Fact]
    public async Task ScanAndOldCatalogKeepTheButtonButExcludeIdenticalCode()
    {
        string[] actions = ["Jump (\"route_2\")", "stop ambient1", "stop ambient4 fadeout 15.0",
            "play ambient1\"audio/demo.mp3\"", "play ambient3 \"audio/demo.mp3\" volume 1."];
        var button = Script("stop ambient1") with { Kind = "ui" };
        var fresh = Scan([.. actions, "\"stop ambient1\""]);
        Assert.Contains(fresh, row => row.Kind == "ui" && row.Text == button.Text);
        Assert.DoesNotContain(fresh, row => row.Kind == "script" && actions.Contains(row.Text));
        var old = await Load([.. actions.Select(Script), button]);
        Assert.Equal(button, Assert.Single(old));
    }

    private static string Message(string body) => "anne_ben_new .append({\"ben\":f\"" + body + "\"})";

    [Theory]
    [InlineData("Meet me outside, {hero_name}.")]
    [InlineData("{hero_name} just called me.")]
    [InlineData("Hey {hero2_name}!! Are you free?")]
    public async Task DynamicMessageWaitsForRuntimeWhileStaticCopiesAndVisibleLabelsSurvive(string text)
    {
        var expression = Script(Message(text));
        Assert.True(RenPyCompiledChat.TryReadPhoneAppend(expression, out var unknown));
        Assert.Null(unknown);
        const string visible = "Meet me outside, Alex.";
        var label = Script(visible) with { Kind = "ui", Source = "game/phone.rpy", Node = "line:3" };
        var literal = expression with { Context = "compiled-marked", Kind = "ui" };
        var rows = await Load(expression, label, literal, Script(Message(visible)));
        Assert.Equal(2, rows.Count);
        Assert.Contains(label, rows);
        Assert.Contains(literal, rows);
        var fresh = Scan(expression.Text, Message(visible));
        Assert.DoesNotContain(fresh, row => row.Text == expression.Text || row.Text.Contains("_name"));
        var message = Assert.Single(fresh, row => row.Kind == "ui" && row.Text == visible);
        Assert.EndsWith("/marked:message", message.Node);
        Assert.Equal(message, Assert.Single(await Load(message)));
    }

    [Theory]
    [InlineData("Hello {player}!")]
    [InlineData("Hello [player_name]!")]
    [InlineData("Hello {player_name!s}!")]
    [InlineData("Hello {player_name:20}!")]
    [InlineData("Hello {player.name}!")]
    [InlineData("Hello {player_name()}!")]
    [InlineData("Hello {{player_name}}!")]
    [InlineData("Hello {player_name} and {host_name}!")]
    [InlineData("Hello {player_name}! {")]
    [InlineData("Hello {player_name")]
    [InlineData("Hello [hero] {player_name}!")]
    [InlineData("Hello \\n{player_name}!")]
    [InlineData("images/Day {player_name}.png")]
    [InlineData("{player_name} ...")]
    public void UnknownPhoneExpressionsAreUnchanged(string text) =>
        Assert.False(RenPyCompiledChat.TryReadPhoneAppend(Script(Message(text)), out _));

    [Fact]
    public async Task DynamicHandlingRequiresTheExactSenderFileAndUnboundScriptContract()
    {
        var row = Script(Message("See you soon, {hero_name}!"));
        CatalogEntry[] keep = [
            row with { Kind = "ui" }, row with { Kind = "menu" }, row with { Kind = "dialogue" },
            row with { Context = "compiled-literal:script.rpyc:text" },
            row with { Context = "compiled-marked" },
            row with { Node = "pickle@0xA/literal:1" }, row with { StoryChapter = 1 },
            row with { Source = "game/tl/en/" + FileName },
            row with { Source = "game/story.rpyc", Context = "compiled:story.rpyc" },
            Script(row.Text.Replace(":f\"", ":\"")), Script(row.Text.Replace("\"ben\"", "\"other\"")),
            Script(row.Text.Replace("\"ben\"", "\"choice\"")), Script(row.Text + " or other()")];
        var rows = await Load(keep);
        Assert.Equal(keep.Length, rows.Count);
        foreach (var entry in keep) Assert.Contains(entry, rows);
    }
}
