using System.IO.Compression;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class StoryChapterIndexTests
{
    [Fact]
    public async Task SourceLabelsPreserveBranchesRepeatedSpeechAndLocalLabelsWithoutScreenButtons()
    {
        var root = Directory.CreateTempSubdirectory("story-labels-");
        try
        {
            var game = root.CreateSubdirectory("game");
            File.WriteAllText(Path.Combine(game.FullName, "part10.rpy"), "label last:\n    \"The end.\"");
            File.WriteAllText(Path.Combine(game.FullName, "part2.rpy"), """
                label prologue(day=2):
                    "Where to?"
                    menu:
                        "Go west":
                            "Fine."
                        "Go east":
                            "Fine."
                    "We leave."
                label .later:
                    "One morning."
                label another:
                    "Another day."
                label .later:
                    "Another morning."
                screen preferences():
                    textbutton "Open settings" action Return()
                """);
            var scan = new GameTextCatalogScanner();
            var raw = scan.ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Contains(raw, row => row.Text == "Open settings");
            var path = Path.Combine(root.FullName, "test.json");
            await scan.SaveCatalogAsync(path, raw);
            var loaded = await scan.LoadCatalogAsync(path);
            foreach (var entries in new[] { raw, loaded })
            {
                var chapters = new StoryChapterIndex(entries, GameEngineKind.RenPy).Chapters;
                Assert.Equal(5, chapters.Count);
                Assert.Equal(["Where to?", "Go west", "Fine.", "Go east", "Fine.", "We leave."],
                    chapters[0].Select(e => e.Text));
                Assert.Equal(["One morning.", "Another day.", "Another morning.", "The end."],
                    chapters.Skip(1).Select(ch => Assert.Single(ch).Text));
                Assert.All(chapters.SelectMany(ch => ch), row =>
                    Assert.Contains(entries, entry => ReferenceEquals(row, entry)));
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompiledLabelBuiltAfterItsChildrenKeepsEachStorySeparate(bool numbered)
    {
        var root = Directory.CreateTempSubdirectory("story-bytecode-");
        try
        {
            var game = root.CreateSubdirectory("game");
            var path = Path.Combine(game.FullName, "story.rpyc");
            using (var file = File.Create(path))
            using (var zip = new ZLibStream(file, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(zip, Encoding.UTF8))
            {
                void Text(string s) { writer.Write((byte)0x8c); writer.Write(s); }
                void Start(string kind, byte line)
                {
                    Text("renpy.ast"); Text(kind);
                    writer.Write(new byte[] { 0x93, 41, 0x81, 125, 40 });
                    if (!numbered) return;
                    Text("linenumber"); writer.Write((byte)'K'); writer.Write(line);
                }
                void End() => writer.Write(new byte[] { 117, 98, 97 });
                void Say(byte line, string what)
                {
                    Start("Say", line);
                    Text("what"); Text(what); End();
                }
                writer.Write(new byte[] { 0x80, 4, 93 });
                Start("Label", 1); Text("block"); writer.Write((byte)']');
                Say(2, "Come here.");
                Start("Menu", 7); Text("items"); writer.Write((byte)']');
                foreach (var choice in new[] { "Wait here", "Follow her", "Wait here" })
                {
                    Text(choice); Text("opaque"); writer.Write((byte)']');
                    writer.Write(new byte[] { 0x87, 97 });
                }
                End();
                Say(15, "Come here."); End();
                Start("Label", 20); Text("block"); writer.Write((byte)']');
                Say(21, "I made it."); End();
                writer.Write((byte)'.');
            }
            var entries = new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
            var chapters = new StoryChapterIndex(entries, GameEngineKind.RenPy).Chapters;
            Assert.Equal(2, chapters.Count);
            Assert.Equal(["Come here.", "Wait here", "Follow her", "Wait here", "Come here."], chapters[0].Select(e => e.Text));
            Assert.Equal("I made it.", Assert.Single(chapters[1]).Text);
            Assert.All(chapters.SelectMany(x => x), e => Assert.Equal("compiled-ast", e.Context));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void EventPagesSortNumericallyAndExcludeBranchLabelsAndUnrelatedRows()
    {
        CatalogEntry E(string text, string node, string context = "event:show-text", string kind = "dialogue")
            => new(kind, text, context, "www/data/Map002.json", "$.events" + node);
        CatalogEntry[] rows =
        [
            E("Last.", "[10].pages[0].list[0].parameters[0]"),
            E("Next page.", "[2].pages[10].list[2].parameters[0]"),
            E("Come here.", "[2].pages[2].list[15].parameters[0]"),
            E("Come here.", "[2].pages[2].list[2].parameters[0]"),
            E("Confirm", "[2].pages[2].list[3].parameters[0][12]", "event:show-choices", "menu"),
            E("Cancel", "[2].pages[2].list[3].parameters[0][2]", "event:show-choices", "menu"),
            E("Confirm", "[2].pages[2].list[4].parameters[1]", "event:choice-branch", "menu"),
            E("Name", "[2].pages[2].list[1].parameters[4]", "event:show-text", "name"),
            new("dialogue", "Common event.", "event:scrolling-text", "data/CommonEvents.json", "$[3].list[8].parameters[0]"),
            new("dialogue", "Historical line.", "", "LiveTranslatorData/runtime-misses.tsv", "line:3")
        ];
        foreach (var engine in new[] { GameEngineKind.RpgMakerMv, GameEngineKind.RpgMakerMz })
        {
            var chapters = new StoryChapterIndex(rows, engine).Chapters;
            Assert.Equal(4, chapters.Count);
            Assert.Same(rows[8], Assert.Single(chapters[0]));
            Assert.Equal([rows[3], rows[5], rows[4], rows[2]], chapters[1]);
            Assert.Same(rows[1], Assert.Single(chapters[2]));
            Assert.Same(rows[0], Assert.Single(chapters[3]));
        }
    }

    [Fact]
    public void LargeLabelsStayIntactAndScreenOrLegacyLiteralHeuristicsStayOut()
    {
        const string source = "game/data.rpa!chapters/act2.rpyc";
        var rows = Enumerable.Range(1, 1000).Reverse()
            .Select(i => new CatalogEntry("dialogue", "Already here.", "compiled-ast", source, $"line:{i}")
                { StoryChapter = 42 }).ToList();
        rows.Add(new("menu", "Settings", "compiled-ast", source, "line:10") { StoryChapter = -1 });
        rows.Add(new("dialogue", "Unverified.", "compiled:act2.rpyc", source, "pickle@0x15"));
        rows.Add(new("menu", "Main menu", "screen:navigation", "game/interface.rpy", "line:14"));
        var chapter = Assert.Single(new StoryChapterIndex(rows, GameEngineKind.RenPy).Chapters);
        Assert.Equal(1000, chapter.Count);
        Assert.Equal("line:1", chapter[0].Node);
        Assert.Equal("line:1000", chapter[^1].Node);
        Assert.Empty(new StoryChapterIndex(rows, GameEngineKind.UnityMono).Chapters);
    }
}
