using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPySourceLanguageLayerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "renpy-source-layer-" + Guid.NewGuid().ToString("N"));
    private string Game => Path.Combine(_root, "game");
    public RenPySourceLanguageLayerTests() => Directory.CreateDirectory(Game);
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void EnglishLayerReplacesOriginalKoreanAndDoesNotScanOtherTranslations()
    {
        Write("script.rpy", "label start:\n    n \"안녕하세요.\"\n    n \"Old English wording.\"\nscreen menu():\n    text \"Settings\"\n    text \"설정\"\n");
        Write("tl/english/story.rpy", """
            # game/script.rpy:2
            translate english start_a1:
                # n "안녕하세요."
                n "Hello [player]!"

            translate english start_a2:
                # n "Old English wording."
                n "New English wording."

            translate english strings:
                old "설정"
                new "Preferences"
            """);
        Write("tl/korean/story.rpy", "translate korean start_a1:\n    n \"다른 번역\"\n");
        Write("tl/english/metadata.json", "{\"text\":\"Metadata is not dialogue.\"}");
        Write("tl/live_translator_schinese/x.rpy", "translate live_translator_schinese strings:\n    old \"Hello\"\n    new \"你好\"\n");
        var layer = RenPySourceLanguageLayer.Load(Game, "en")!;
        var entries = new GameTextCatalogScanner(sourceLanguage: "en", sourceLayer: layer).ScanDirectory(_root, GameEngineKind.RenPy);
        Assert.Equal("english", layer.LanguageName);
        Assert.Contains(entries, e => e.Text == "Hello [player]!" && e.Context == "translate:start_a1" && e.Source == "game/tl/english/story.rpy" && e.Node == "line:4");
        Assert.Contains(entries, e => e.Text == "New English wording.");
        Assert.Contains(entries, e => e.Text == "Preferences");
        Assert.Contains(entries, e => e.Text == "Settings");
        Assert.DoesNotContain(entries, e => e.Text.Contains("안녕") || e.Text.Contains("설정") || e.Text == "Old English wording." || e.Text.Contains("Metadata") || e.Text.Contains("你好"));
    }

    [Fact]
    public void BlocksPreserveIdentifiersBodySemanticsLocationsAndFileOrder()
    {
        Write("tl/English/z.rpy", "# game/chapter.rpy:22\ntranslate English chapter_fed3:\n    voice \"voice.ogg\"\n    n happy \"Second line [name]!\" nointeract\n    extend \" And more.\"\n    with dissolve\n\n# game/chapter.rpy:28\ntranslate English chapter_fed4:\n    n \"Third line.\"\n");
        Write("tl/English/a.rpy", "translate English chapter_fed2:\n    n \"First line.\"\n");
        var layer = RenPySourceLanguageLayer.Load(Game, "en-US")!;
        Assert.Equal("English", layer.LanguageName);
        Assert.Equal(new[] { "chapter_fed2", "chapter_fed3", "chapter_fed4" }, layer.DialogueBlocks.Select(b => b.Identifier));
        var block = layer.DialogueBlocks[1];
        Assert.Equal("game/chapter.rpy", block.OriginalSource);
        Assert.Equal(22, block.OriginalLine);
        Assert.Equal(28, layer.DialogueBlocks[2].OriginalLine);
        Assert.Equal("    voice \"voice.ogg\"", block.Statements[0]);
        Assert.Contains("nointeract", block.Statements[1]);
        Assert.Equal("    with dissolve", block.Statements[^1]);
        Assert.DoesNotContain(layer.CatalogEntries, e => e.Text == "voice.ogg");
        Assert.Equal(new[] { "First line.", "Second line [name]!", " And more.", "Third line." }.Select(s => s.Trim()), layer.CatalogEntries.Select(e => e.Text));
    }

    [Fact]
    public void StringsUseNewTextAndPreserveEscapesAndEmptyFallback()
    {
        Write("tl/english/common.rpy", "translate english strings:\n    old \"기본\"\n    new u\"A # sign \\u0042 \\n [name] {b}bold{/b}\" # comment\n    old \"숨김\"\n    new \"\"\n");
        var layer = RenPySourceLanguageLayer.Load(Game, "en")!;
        Assert.Equal(2, layer.Strings.Count);
        Assert.Equal("A # sign B \n [name] {b}bold{/b}", layer.Strings[0].Translation);
        Assert.Equal("", layer.Strings[1].Translation);
        Assert.Single(layer.CatalogEntries);
        Assert.Equal("기본", layer.Strings[0].Original);
    }

    [Theory]
    [InlineData("translate english python:\n    pass\n")]
    [InlineData("translate english style default:\n    font \"font.ttf\"\n")]
    [InlineData("init python:\n    raise Exception('never execute')\n")]
    [InlineData("translate korean start_a:\n    n \"Korean layer disguised by folder.\"\n")]
    [InlineData("translate english strings:\n    old \"Only old.\"\n")]
    [InlineData("translate english strings:\n    old \"x\"\n    new make_text()\n")]
    [InlineData("translate english strings:\n    old \"x\"\n    new \"a\" + \"b\"\n")]
    [InlineData("translate english strings:\n    old \"x\"\n    new \"\"\"multiline\"\"\"\n")]
    [InlineData("translate english start_a:\n    # no body\n")]
    [InlineData("# empty layer\n")]
    public void UnsupportedOrMalformedSelectedLayersFailExplicitly(string script)
    {
        Write("tl/english/story.rpy", script);
        Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en"));
    }

    [Fact]
    public void MatchedCompiledFileIsNotReadButCompiledOnlyLayerFails()
    {
        Write("tl/english/story.rpy", "translate english start_a:\n    n \"Readable source.\"\n");
        Write("tl/english/story.rpyc", "malicious pickle marker; never unpickle");
        Assert.Single(RenPySourceLanguageLayer.Load(Game, "en")!.DialogueBlocks);
        Write("tl/english/other.rpyc", "not recoverable source");
        Assert.Contains("RPYC", Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en")).Message);
    }

    [Fact]
    public void DuplicateDialogueIdAndConflictingStringFail()
    {
        Write("tl/english/story.rpy", "translate english start_a:\n    n \"One.\"\ntranslate english start_a:\n    n \"Two.\"\n");
        Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en"));
        Write("tl/english/story.rpy", "translate english strings:\n    old \"x\"\n    new \"First\"\n    old \"x\"\n    new \"Second\"\n");
        Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en"));
    }

    [Fact]
    public void IdenticalRepeatedStringDeduplicatesButDifferentLanguageAliasesAreAmbiguous()
    {
        Write("tl/english/a.rpy", "translate english strings:\n    old \"x\"\n    new \"First\"\n    old \"x\"\n    new \"First\"\n");
        Assert.Single(RenPySourceLanguageLayer.Load(Game, "en")!.Strings);
        Write("tl/en/a.rpy", "translate en start_a:\n    n \"Another layer.\"\n");
        Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en"));
    }

    [Fact]
    public void NoMatchingLayerKeepsNormalOriginalEnglishScanning()
    {
        Write("story.rpy", "label start:\n    n \"Original English.\"\n");
        Write("tl/japanese/story.rpy", "translate japanese start_a:\n    n \"日本語\"\n");
        Assert.Null(RenPySourceLanguageLayer.Load(Game, "en"));
        Assert.Contains(new GameTextCatalogScanner(sourceLanguage: "en").ScanDirectory(_root, GameEngineKind.RenPy), e => e.Text == "Original English.");
    }

    [Fact]
    public void OldRuntimeMissesInAnotherScriptCannotBecomeEnglishRequests()
    {
        Write("story.rpy", "label start:\n    n \"한글 원문\"\n    n \"English left intact.\"\n");
        var entries = new GameTextCatalogScanner(sourceLanguage: "en").ScanDirectory(_root, GameEngineKind.RenPy);
        Assert.DoesNotContain(entries, e => e.Text.Contains("한글"));
        Assert.Contains(entries, e => e.Text == "English left intact.");
    }

    [Theory]
    [InlineData("en", "A [한글_variable] {font=한글.ttf}name", true)]
    [InlineData("en", "Actual 한글 text", false)]
    [InlineData("en", "Hello 日本語", false)]
    [InlineData("en", "Привет", false)]
    [InlineData("ko", "한국어", true)]
    [InlineData("ja", "日本語", true)]
    [InlineData("ru", "Привет Alice", true)]
    public void SourceScriptCheckDoesNotUseInterpolationOrTagsAsEvidence(string language, string text, bool expected)
        => Assert.Equal(expected, RenPySourceLanguageLayer.IsCompatibleSourceText(text, language));

    [Fact]
    public void RpaSourceSupportedAndLooseFilesShadowTheSameVirtualPath()
    {
        CreateRpa("archive.rpa", "tl/english/story.rpy", "translate english start_a:\n    n \"Archived English.\"\n");
        var archived = RenPySourceLanguageLayer.Load(Game, "en")!;
        Assert.Equal("game/archive.rpa!tl/english/story.rpy", archived.DialogueBlocks.Single().Source);
        Assert.Equal("tl/english/story.rpy", archived.Files.Single().RelativePath);
        Write("tl/english/story.rpy", "translate english start_a:\n    n \"Loose English.\"\n");
        var loose = RenPySourceLanguageLayer.Load(Game, "en")!;
        Assert.Single(loose.DialogueBlocks);
        Assert.Equal("Loose English.", loose.CatalogEntries.Single().Text);
    }

    [Fact]
    public void RpaOtherLanguageDoesNotBecomeSourceAndCompiledOnlyCannotFallback()
    {
        CreateRpa("archive.rpa", "tl/korean/story.rpy", "translate korean start_a:\n    n \"한국어\"\n");
        Assert.Null(RenPySourceLanguageLayer.Load(Game, "en"));
        CreateRpa("archive.rpa", "tl/english/story.rpyc", "pickle is data only");
        Assert.Contains("RPYC", Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en")).Message);
    }

    [Fact]
    public void EmptyRpaFilenameDoesNotBlockAnOtherwiseReadableSourceLanguage()
    {
        CreateRpaArchive("archive.rpa",
            new("", "# Archive root metadata; not an addressable file."),
            new("tl/english/story.rpy", "translate english start_a:\n    n \"Archived English.\"\n"));
        var inventory = RenPyLanguageInventory.Read(Game);
        var evidence = Assert.Single(inventory);
        Assert.Equal("english", evidence.Name);
        Assert.Equal(1, evidence.SourceFiles);

        var layer = RenPySourceLanguageLayer.Load(Game, "en")!;
        Assert.Equal("Archived English.", Assert.Single(layer.CatalogEntries).Text);
        var plan = RenPyLaunchLanguagePlan.Inspect(Game, "en");
        Assert.Equal("english", plan.RuntimeSourceLanguage);
        Assert.NotNull(plan.Layer);
        Assert.False(plan.RuntimeOnly);
        Assert.Null(plan.Notice);
        Assert.False(File.Exists(Path.Combine(Game, "story.rpy")));
    }

    [Fact]
    public void AnRpaContainingOnlyAnEmptyFilenameHasNoSourceLanguage()
    {
        CreateRpaArchive("archive.rpa", new RpaTestEntry("", "# Archive root metadata."));
        Assert.Empty(RenPyLanguageInventory.Read(Game));
        Assert.Null(RenPySourceLanguageLayer.Load(Game, "en"));
        var plan = RenPyLaunchLanguagePlan.Inspect(Game, "en");
        Assert.Empty(plan.Languages);
        Assert.Null(plan.Layer);
        Assert.Null(plan.RuntimeSourceLanguage);
        Assert.Null(plan.Notice);
    }

    [Theory]
    [InlineData(true, 0, "invalid entry")]
    [InlineData(false, 1_048_577, "oversized prefix")]
    public void StrictArchiveValidationStillRejectsInvalidNonEmptyEntries(bool invalidTuple, int prefixLength, string reason)
    {
        CreateRpaArchive("archive.rpa",
            new RpaTestEntry("tl/english/story.rpy", "translate english start_a:\n    n \"Archived English.\"\n", invalidTuple, prefixLength));
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RenPyLanguageInventory.Read(Game)).Message);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en")).Message);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RenPyLaunchLanguagePlan.Inspect(Game, "en")).Message);
    }

    [Theory]
    [InlineData("GLOBAL", 0x63)]
    [InlineData("REDUCE", 0x52)]
    public void EmptyRpaFilenameDoesNotBypassPrimitiveGraphOpcodeRejection(string opcode, int expectedCode)
    {
        CreateRpaArchive("archive.rpa", new RpaTestEntry("", "Never execute archive code.", ForbiddenOpcode: opcode));
        var reason = $"Executable pickle opcode 0x{expectedCode:X2} is forbidden";
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RenPyLanguageInventory.Read(Game)).Message);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en")).Message);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RenPyLaunchLanguagePlan.Inspect(Game, "en")).Message);
    }

    [Fact]
    public void UnsafeArchivePathIsRejectedBeforeExtraction()
    {
        CreateRpa("archive.rpa", "tl/english/../escape.rpy", "translate english start_a:\n    pass\n");
        Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en"));
        Assert.False(File.Exists(Path.Combine(Game, "escape.rpy")));
    }

    [Fact]
    public void InvalidUtf8AndCancellationAreNotSilentlySwallowed()
    {
        Write("tl/english/a.rpy", "");
        File.WriteAllBytes(Path.Combine(Game, "tl", "english", "a.rpy"), [0xff, 0xfe, 0xff]);
        Assert.Throws<InvalidDataException>(() => RenPySourceLanguageLayer.Load(Game, "en"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => RenPySourceLanguageLayer.Load(Game, "en", cancellation.Token));
    }

    private void Write(string path, string text)
    {
        var target = Path.Combine(Game, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, text, new UTF8Encoding(false));
    }

    private void CreateRpa(string path, string entryName, string text)
        => CreateRpaArchive(path, new RpaTestEntry(entryName, text));

    private sealed record RpaTestEntry(string Name, string Text, bool InvalidTuple = false, int PrefixLength = 0,
        string ForbiddenOpcode = "");

    private void CreateRpaArchive(string path, params RpaTestEntry[] entries)
    {
        var contents = entries.Select(entry => Encoding.UTF8.GetBytes(entry.Text)).ToArray();
        var headerLength = Encoding.ASCII.GetByteCount("RPA-3.0 0000000000000000 00000000\n");
        using var pickle = new MemoryStream();
        using (var writer = new BinaryWriter(pickle, Encoding.UTF8, true))
        {
            writer.Write(new byte[] { 0x80, 0x02, (byte)'}' });
            var offset = headerLength;
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                var name = Encoding.UTF8.GetBytes(entry.Name);
                writer.Write((byte)'X'); writer.Write(name.Length); writer.Write(name);
                if (entry.ForbiddenOpcode.Length > 0)
                {
                    if (entry.ForbiddenOpcode == "GLOBAL") writer.Write(Encoding.ASCII.GetBytes("cbuiltins\nstr\n"));
                    else writer.Write(new byte[] { (byte)')', (byte)')', (byte)'R' });
                    writer.Write((byte)'s');
                    offset += contents[index].Length;
                    continue;
                }
                writer.Write(new byte[] { (byte)']', (byte)'(', (byte)'J' });
                writer.Write(offset);
                if (!entry.InvalidTuple)
                {
                    writer.Write((byte)'J'); writer.Write(contents[index].Length);
                    if (entry.PrefixLength > 0)
                    {
                        writer.Write((byte)'B'); writer.Write(entry.PrefixLength);
                        writer.Write(new byte[entry.PrefixLength]);
                    }
                    else writer.Write((byte)'N');
                }
                writer.Write(new byte[] { (byte)'t', (byte)'a', (byte)'s' });
                offset += contents[index].Length;
            }
            writer.Write((byte)'.');
        }
        using var archive = File.Create(Path.Combine(Game, path));
        archive.Write(Encoding.ASCII.GetBytes($"RPA-3.0 {headerLength + contents.Sum(content => content.Length):X16} 00000000\n"));
        foreach (var content in contents) archive.Write(content);
        using var zlib = new ZLibStream(archive, CompressionLevel.Fastest, true);
        zlib.Write(pickle.ToArray());
    }
}
