namespace TranslatorLab.App.Tests;

public sealed class RenPyScreenAlternativeTests
{
    private static List<CatalogEntry> Read(string source)
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(source.Split('\n'),"game/story.rpy","fixture",rows,default);
        return rows;
    }

    [Fact]
    public void RenPyKeepsSafeStylesAndStoryIdentityWithoutWeakeningTheGenericFilter()
    {
        Assert.False(GameTextCatalogScanner.IsPlayerVisibleCandidate("{b}Run!{/b}"));
        var rows = Read("""
            label start:
                tina "{b}Run!{/b}"
                tina "--Hey!-- Wait here!"
                menu:
                    "{color=#ffaa00}Confirm{/color}":
                        pass
            screen notes():
                text "{size=-12}{b}Notes:[count]{/b}{/size}"
            """);
        Assert.Contains(rows,r=>r.Kind=="dialogue" && r.Text=="{b}Run!{/b}" && r.StoryChapter==1);
        Assert.Contains(rows,r=>r.Kind=="dialogue" && r.Text=="--Hey!-- Wait here!");
        Assert.Contains(rows,r=>r.Kind=="menu" && r.Text=="{color=#ffaa00}Confirm{/color}" && r.StoryChapter==1);
        Assert.Contains(rows,r=>r.Kind=="ui" && r.Text=="{size=-12}{b}Notes:[count]{/b}{/size}" && r.StoryChapter==0);
    }

    [Theory]
    [InlineData("{b}icon.png{/b}")]
    [InlineData("{b}images/door.png{/b}")]
    [InlineData("{b}loader_id{/b}")]
    [InlineData("{size=7}[value]{/size}")]
    [InlineData("{i}Title{/u}")]
    [InlineData("{color=[shade]}Title{/color}")]
    [InlineData("{a=jump:next}Title{/a}")]
    [InlineData("--flag")]
    public void InvisibleTechnicalAndMalformedTextCannotUseTheException(string text)
    {
        Assert.False(RenPySourceReader.VisibleDisplayException("dialogue",text));
        Assert.Empty(Read($"label start:\n    tina \"{text}\""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiteralChoicesNeedAnActualWholeScreenSubstitutionInEitherFileOrder(bool first)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("game");
            File.WriteAllText(Path.Combine(dir.FullName,first ? "a.rpy" : "z.rpy"),"""
                label start:
                    $ message = renpy.random.choice([
                        "Wait [player]!",
                        "Go " "now.",
                        "icon.png",
                        "images/x.webp",
                        "no_identifier",
                        "{b}Hi{/b}"
                    ])
                    $ other = renpy.random.choice(["Not selected."])
                    $ tip = renpy.random.choice(["Second notice."])
                """);
            File.WriteAllText(Path.Combine(dir.FullName,"middle.rpy"),"""
                screen notices():
                    text renpy.substitute("{color=AF1200}{size=%d}[message]{/size}{/color}" % font_size):
                        xalign 0.1
                    text renpy.substitute("[message]")
                    text renpy.substitute("[tip]")
                """);
            var rows = new GameTextCatalogScanner().ScanDirectory(root.FullName,GameEngineKind.RenPy)
                .Where(r=>r.Context=="screen:substitute").ToArray();
            Assert.Equal(4,rows.Length);
            Assert.All(rows,r=>Assert.True(r.Kind=="ui" && r.StoryChapter==0));
            Assert.Contains(rows,r=>r.Text=="Wait [player]!");
            Assert.Contains(rows,r=>r.Text=="Go now.");
            Assert.Contains(rows,r=>r.Text=="{b}Hi{/b}");
            Assert.Contains(rows,r=>r.Text=="Second notice.");
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void NoSpeculativeEvaluationOfBranchesVariableReferencesOrMixedTemplates()
    {
        var rows = Read("""
            label start:
                $ event = renpy.random.choice(["Unshown event."])
                $ message = renpy.random.choice(["Mixed expression.", func()])
                $ message = random.choice(["Not a RenPy choice."])
                $ suffix = renpy.random.choice(["Mixed template."])
                $ footer = renpy.random.choice(["Trailing expression."])
                $ speaker = renpy.random.choice(["Dialogue only."])
                tina "[speaker]"
            screen notes():
                text renpy.substitute("[message]")
                text renpy.substitute("Prefix [suffix]")
                text renpy.substitute("[footer]") + suffix
            """);
        Assert.DoesNotContain(rows,r=>r.Context=="screen:substitute");
    }
}
