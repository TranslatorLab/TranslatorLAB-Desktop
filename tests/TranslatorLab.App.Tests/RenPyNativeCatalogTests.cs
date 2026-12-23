namespace TranslatorLab.App.Tests;

public sealed class RenPyNativeCatalogTests
{
    [Theory]
    [InlineData("tl/chinese/script.rpy", true)]
    [InlineData("tl/live_translator_schinese/live_translator/strings.rpy", true)]
    [InlineData("game/tl/japanese/script.rpyc", true)]
    [InlineData("tl\\chinese\\script.rpyc", true)]
    [InlineData("zz_live_translator_languages.rpy", true)]
    [InlineData("zz_live_translator_languages.rpyc", true)]
    [InlineData(@"game\fonts\live_translator\OFL.txt", true)]
    [InlineData("FONTS/Live_Translator/NOTOSANS-ofl.TXT", true)]
    [InlineData("game/fonts/live_translator/chapter.txt", false)]
    [InlineData("game/fonts/live_translator/script.rpy", false)]
    [InlineData("game/story/OFL.txt", false)]
    [InlineData("story/chapter1.rpy", false)]
    [InlineData("battle/tl_scene.rpy", false)]
    public void CatalogNeverTranslatesTranslationOutput(string path, bool ignored) =>
        Assert.Equal(ignored, GameTextCatalogScanner.IsRenPyTranslationOutput(path));

    private const string Chat = """
        ('friend', 2, (
            ('C', 'w02_d0'),
            ('M', 'friend:02:0001', 'me', 10, 't', 'The kettle is still warm.', None),
            ('IF', 'never translate this flag', 'jump', 'skip'),
            ('M', 'friend:02:0002', 'friend', 11, 'i', 'never translate this asset', None),
            ('C', 'w02_d1'),
            ('M', 'friend:02:0003', 'friend', 12, 't', 'Let\'s have tea.', None),
            ('E',),
        ))
        """;

    [Fact]
    public void ChatDefinitionsKeepOnlyVisibleTextMessagesInTheirOriginalChapters()
    {
        var root = Directory.CreateTempSubdirectory("chat-catalog-").FullName;
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "game", "data", "chats", "week02")).FullName;
            var padding = string.Concat(Enumerable.Repeat("    ('#', '" + new string('x', 500) + "'),\n", 140));
            var body = Chat.ReplaceLineEndings("\n").Replace("    ('IF'", padding + "    ('IF'");
            using var compressed = new MemoryStream();
            using (var z = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Fastest, true))
            using (var writer = new BinaryWriter(z))
            {
                void Text(string s)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(s);
                    writer.Write((byte)'X'); writer.Write(bytes.Length); writer.Write(bytes);
                }
                writer.Write("crenpy.ast\nDefine\n)"u8); writer.Write((byte)0x81); writer.Write("}("u8);
                Text("varname"); Text("ls_seg_friend_02"); Text("linenumber"); writer.Write("K\u0003"u8);
                Text("code"); writer.Write("crenpy.ast\nPyCode\n)"u8); writer.Write((byte)0x81);
                writer.Write("K\u0001"u8); Text(body); writer.Write((byte)0x86); writer.Write("bub."u8);
            }
            using (var file = new BinaryWriter(File.Create(Path.Combine(dir, "friend.rpyc"))))
            {
                file.Write("RENPY RPC2"u8); file.Write(1); file.Write(34); file.Write((int)compressed.Length);
                file.Write(new byte[12]); file.Write(compressed.ToArray());
            }
            var rows = new GameTextCatalogScanner().ScanDirectory(root, GameEngineKind.RenPy);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal("ui", r.Kind));
            var chapters = new StoryChapterIndex(rows, GameEngineKind.RenPy).Chapters;
            Assert.Equal(new[] { "The kettle is still warm.", "Let's have tea." },
                chapters.Select(c => Assert.Single(c).Text));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void InvalidChatShapeCannotPublishAPrefix()
    {
        const string file = "game/data/chats/week02/friend.rpyc";
        var body = Chat.ReplaceLineEndings("\n");
        foreach (var bad in new[] {body.Replace("'skip'", "some_call()"), body.Replace("0003", "0001"),
            body.Replace("'friend:02:0003'", "'other:02:0003'"), body + "\n", body.Replace("('E',)", "('K',)"),
            body.Replace("jump", new string('x', 4097)), body.Replace("12, 't'", "12, 'unknown'") })
            Assert.Empty(RenPyCompiledChat.Read(file, ("ls_seg_friend_02",bad,3), default));
        Assert.Empty(RenPyCompiledChat.Read(file, ("other",body,3), default));
        Assert.Empty(RenPyCompiledChat.Read("game/friend.rpyc", ("ls_seg_friend_02",body,3), default));
    }

    [Fact]
    public void ManagedFontNoticesAloneDoNotCreateAStoryCatalog()
    {
        var root = Directory.CreateTempSubdirectory("renpy-notices-").FullName;
        try
        {
            var fonts = Directory.CreateDirectory(Path.Combine(root, "game", "fonts", "live_translator")).FullName;
            File.WriteAllText(Path.Combine(fonts, "OFL.txt"), "This license permits redistribution.");
            File.WriteAllText(Path.Combine(fonts, "NotoSans-OFL.txt"), "These fonts are provided without warranty.");
            var scanner = new GameTextCatalogScanner();
            Assert.Empty(scanner.ScanDirectory(root, GameEngineKind.RenPy));

            File.WriteAllText(Path.Combine(root, "game", "OFL.txt"), "This letter belongs to the captain.");
            File.WriteAllText(Path.Combine(fonts, "story.txt"), "The lost journal was finally found.");
            File.WriteAllText(Path.Combine(root, "game", "story.rpy"), "label start:\n    \"Come upstairs.\"\n");
            var entries = scanner.ScanDirectory(root, GameEngineKind.RenPy);
            Assert.Equal(3, entries.Count);
            Assert.Contains(entries, e => e.Text == "Come upstairs.");
            Assert.Contains(entries, e => e.Text == "This letter belongs to the captain.");
            Assert.Contains(entries, e => e.Text == "The lost journal was finally found.");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LooseNativeAndThirdPartyTranslationsAreExcludedFromRealScan()
    {
        var root = Path.Combine(Path.GetTempPath(), "native-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "game", "tl", "chinese"));
        try
        {
            File.WriteAllText(Path.Combine(root, "game", "story.rpy"), "label start:\n    \"The original story.\"\n");
            File.WriteAllText(Path.Combine(root, "game", "tl", "chinese", "script.rpy"), "translate chinese strings:\n    old \"Translation output must never be input.\"\n    new \"译文\"\n");
            File.WriteAllText(Path.Combine(root, "game", "zz_live_translator_languages.rpy"), "screen language_picker():\n    text \"Native picker label.\"\n");
            var entries = new GameTextCatalogScanner().ScanDirectory(root, GameEngineKind.RenPy);
            Assert.Contains(entries, item => item.Text == "The original story.");
            Assert.DoesNotContain(entries, item => item.Text.Contains("Translation output", StringComparison.Ordinal) || item.Text == "Native picker label.");
        }
        finally { Directory.Delete(root, true); }
    }
}
