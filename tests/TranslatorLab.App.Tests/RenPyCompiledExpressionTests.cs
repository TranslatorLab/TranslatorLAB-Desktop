using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledExpressionTests
{
    private static CatalogEntry Script(string text) =>
        new("script", text, "compiled:story.rpyc", "game/archive.rpa!story.rpyc", "pickle@0x42");

    [Theory]
    [InlineData("9 in actor_4.data_list")]
    [InlineData("10 not in state_5.data_list")]
    [InlineData("2 in chapters_seen and 1.5 not in flags_2.events")]
    [InlineData("2 in chapters_seen and not (1 in vars or 5 in stage.history)")]
    [InlineData("5 in flags.events and 'closed' not in flags.events and stage.count > 2")]
    [InlineData("1 <= clock.get() <= 4.5 and actor.loc == main.loc")]
    [InlineData("(clock.day == 1 and clock.get() >= 3.5) or (clock.day == 2 and 8.5 <= clock.get() <= 9.0)")]
    [InlineData("2 < current_time < 9 and user.loc in ['market', 'town']")]
    [InlineData("3 <= clock.get() < 10 and dice2(6) <= 4 and event_2.count > 1")]
    [InlineData("play sound2 \"music/sounds/effect.ogg\" fadein 1 fadeout 1")]
    [InlineData("queue music 'theme.OGG' loop")]
    [InlineData("play sound 'audio/notification' fadeout .5")]
    [InlineData("stop voice_f")]
    [InlineData("stop ambient fadeout .25")]
    [InlineData("phone_channel_data[current_phone_view][\"display_name\"]")]
    [InlineData("phone_config[\"message_font_size\"]")]
    [InlineData("phone_channels[current_phone_view]")]
    [InlineData("entry[\"condition\"] is None")]
    [InlineData("account['avatar'] and renpy.loadable(account['avatar'])")]
    [InlineData("stop movie")]
    [InlineData("stop  asound2")]
    [InlineData("stop _movie_3 fadeout 1")]
    [InlineData("window auto")]
    [InlineData("[renpy.music.stop(channel=ch, fadeout=1) for ch in list(renpy.audio.audio.channels)]")]
    [InlineData("f\"{get_local('status')} {get_local('value')}\"")]
    [InlineData("f\"({get_local(actor.title)})\"")]
    [InlineData("f\"{get_local('time')} {clock.hour} {get_unit('hour')}\"")]
    public void OnlyUnboundPickleScriptsAreDropped(string text)
    {
        var entry = Script(text);
        Assert.True(RenPyCompiledMetadata.IsUnboundExpression("script", text));
        Assert.True(RenPyCompiledMetadata.IsControl(entry));
        Assert.True(RenPyCompiledMetadata.IsControl(entry with { Source = "game/module.rpymc" }));
        foreach (var kind in new[] { "ui", "menu", "dialogue", "name", "text" })
            Assert.False(RenPyCompiledMetadata.IsControl(entry with { Kind = kind }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Context = "compiled-marked" }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Context = "compiled-literal:story.rpyc:text" }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Node = "line:7" }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { StoryChapter = 2 }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Source = "game/story.rpy" }));
    }

    [Theory]
    [InlineData("3 in stock")]
    [InlineData("5 not in stock")]
    [InlineData("2 in 1")]
    [InlineData("1 in 10 players")]
    [InlineData("2 in carry_bag remaining")]
    [InlineData("3 in store.items, 4 on the way.")]
    [InlineData("3 in store.items and (4 in store.items")]
    [InlineData("4 in stock and 2 in reserve")]
    [InlineData("Keep 9 in actor_4.data_list for the tutorial.")]
    [InlineData("Stop movie")]
    [InlineData("stop movie playback")]
    [InlineData("stop here")]
    [InlineData("stop ambient noise")]
    [InlineData("by + 8")]
    [InlineData("contact[name]")]
    [InlineData("phone_number[0] unavailable")]
    [InlineData("entry[\"condition\"] is None today")]
    [InlineData("window automatically closes")]
    [InlineData("play music")]
    [InlineData("play song \"Day/Night\"")]
    [InlineData("play sound \"ring.ogg\" to preview the alert")]
    [InlineData("f\"Find {get_local('location')} now\"")]
    [InlineData("f\"{get_local('location')} / town\"")]
    [InlineData("Press [key] to play music.")]
    public void AmbiguousOrPlayerFacingStringsSurvive(string text) =>
        Assert.False(RenPyCompiledMetadata.IsControl(Script(text)));

    [Fact]
    public async Task FreshPickleScanAndOldCatalogReloadUseTheSameRule()
    {
        var root = Directory.CreateTempSubdirectory("renpy-unbound-");
        try
        {
            var game = root.CreateSubdirectory("game");
            string[] code = ["7 in party.flags", "play music \"audio/main.ogg\" fadein 1",
                "stop movie", "f\"{get_local('city')} {selected_city}\""];
            const string visible = "Meet me by the station.";
            using (var file = File.Create(Path.Combine(game.FullName, "story.rpyc")))
            using (var zip = new ZLibStream(file, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(zip))
            {
                // Inert pickle containing strings only. The quoted string is
                // a display literal even though its contents resemble a command.
                writer.Write(new byte[] { 0x80, 4, (byte)']', (byte)'(' });
                foreach (var text in code.Append(visible).Append("\"stop movie\""))
                {
                    var data = Encoding.UTF8.GetBytes(text);
                    writer.Write((byte)'X');
                    writer.Write(data.Length);
                    writer.Write(data);
                }
                writer.Write(new byte[] { (byte)'e', (byte)'.' });
            }
            var scanner = new GameTextCatalogScanner();
            var fresh = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Contains(fresh, row => row.Text == visible);
            Assert.Contains(fresh, row => row.Kind == "ui" && row.Text == "stop movie");
            Assert.DoesNotContain(fresh, row => row.Kind == "script" && code.Contains(row.Text));

            var path = Path.Combine(root.FullName, "old.json");
            var entries = code.Select(Script).Append(Script(visible))
                .Append(Script("stop movie") with { Kind = "ui" }).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(path, bytes);
            var loaded = await scanner.LoadCatalogAsync(path);
            Assert.Equal(2, loaded.Count);
            Assert.Contains(loaded, row => row.Text == visible);
            Assert.Contains(loaded, row => row.Kind == "ui" && row.Text == "stop movie");
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }
}
