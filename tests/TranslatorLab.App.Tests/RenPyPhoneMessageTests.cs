using System.IO.Compression;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPyPhoneMessageTests
{
    private const string Code = """
        def initial_messages():
            send_phone_message("Teacher Internal", "Class starts tomorrow, [player]!", "class_dm", do_pause=False)
            send_phone_message(phone_config["phone_player_name"], "Okay!", "class_dm", 3)
            send_phone_message("Tutor", "images/My Photo.jpg", "class_dm", 2, summary_alt="Teacher Photo", do_pause=False)
            send_phone_message("Tutor", "Don't be late.", "class_dm")
            send_phone_message(
                sender="Friend", message_text="See you at lunch! 🌞",
                channel_name="friend_dm", message_kind=3, do_pause=False)
            send_phone_message("Tutor", "Okay!", "class_dm")
        """;

    private static IReadOnlyList<CatalogEntry> Scan(string code, bool source, bool compiled)
    {
        var root = Directory.CreateTempSubdirectory("phone-reader-");
        try
        {
            var game = root.CreateSubdirectory("game");
            var file = Path.Combine(game.FullName, "phone.rpy");
            if (source) File.WriteAllText(file, "init python:\n    " + code.ReplaceLineEndings("\n").Replace("\n", "\n    "));
            if (compiled)
            {
                using var writer = new BinaryWriter(new ZLibStream(File.Create(file+"c"), CompressionLevel.Fastest));
                var bytes = Encoding.UTF8.GetBytes(code);
                writer.Write(new byte[] { 0x80, 4, (byte)'X' });
                writer.Write(bytes.Length);
                writer.Write(bytes);
                writer.Write((byte)'.');
            }
            return new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void LiteralMessagesKeepTextWidgetKeysAndConsecutiveChannelOrder(bool source, bool compiled)
    {
        var rows = Scan(Code, source, compiled);
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("ui", row.Kind);
            Assert.Equal("compiled-chat", row.Context);
            Assert.Equal(source ? "game/phone.rpy" : "game/phone.rpyc", row.Source);
            Assert.True(row.StoryChapter > 0);
        });
        var chapters = new StoryChapterIndex(rows, GameEngineKind.RenPy).Chapters;
        Assert.Equal([3, 1, 1], chapters.Select(c => c.Count));
        Assert.Equal(["Class starts tomorrow, [player]!", "Okay!", "Don't be late.", "See you at lunch! 🌞", "Okay!"],
            chapters.SelectMany(c => c).Select(e => e.Text));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DynamicAndNonTextArgumentsNeverBecomeLooseLabels(bool source, bool compiled)
    {
        const string calls = """
            send_phone_message("Hidden sender", "Time marker", "group", 1)
            send_phone_message("Hidden sender", "Hidden photo", "group", message_kind=2, summary_alt="Photo summary")
            send_phone_message("Hidden sender", "Dynamic type", "group", message_kind=mode)
            send_phone_message("Hidden sender", "Unknown channel", channel)
            send_phone_message("Hidden sender", "Prefix " + value, "group")
            send_phone_message("Hidden sender", "Not a picture.webp", "group")
            send_phone_message("Hidden sender", "Unknown flag", "group", debug=True)
            send_phone_message("Hidden sender", "Duplicate", "group", message_text="Other value")
            send_phone_message("Hidden sender", "Malformed", "group",,)
            send_phone_message("Hidden sender", "[dynamic]", "group")
            send_phone_message("Hidden sender", "Visible message.", "group")
            """;
        Assert.Equal("Visible message.", Assert.Single(Scan(calls, source, compiled)).Text);
    }

    [Fact]
    public void UnrelatedCompiledDisplayFieldInTheSameContainerSurvives()
    {
        var rows = Scan("entry(title=\"Room settings\")\n" + Code, false, true);
        Assert.Contains(rows, e => e.Text == "Room settings" && e.Context.StartsWith("compiled-literal:"));
        Assert.Equal(5, rows.Count(e => e.Context == "compiled-chat"));
    }

    [Fact]
    public void SameChannelInDifferentLabelsDoesNotShareStoryContext()
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines([
            "label first:",
            "    $ send_phone_message('x', 'First call.', 'a')",
            "label second:",
            "    $ send_phone_message('x', 'Another call.', 'a')",
        ], "game/story.rpy", "fixture", rows, default);
        Assert.Equal(2, new StoryChapterIndex(rows, GameEngineKind.RenPy).Chapters.Count);
    }

    [Fact]
    public void DollarCallsExcludeLookalikesCommentsAndExamples()
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines([
            "label start:",
            "    # $ send_phone_message('x', 'Comment', 'a')",
            "    $ other.send_phone_message('x', 'Unknown method', 'a')",
            "    $ example = \"send_phone_message('x', 'Quoted code', 'a')\"",
            "    $ send_phone_message('x', 'On my way!', 'a')",
        ], "game/story.rpy", "fixture", rows, default);
        Assert.Equal("On my way!", Assert.Single(rows).Text);
        Assert.Equal("line:5", rows[0].Node);
    }
}
