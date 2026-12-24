namespace TranslatorLab.App.Tests;

public sealed class DialogueChoiceInventoryTests
{
    [Fact]
    public void NestedMenusAndJumpTargetsPreserveSiblingsAndTheChapter()
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines("""
            label start:
                menu:
                    "Which route?"
                    "Go left" if ready:
                        label optional_target:
                            menu:
                                "Try again":
                                    pass
                                "Stop here":
                                    pass
                    "{color=#fff}????{/color}" if hidden:
                        pass
                    "Go right":
                        pass
            label next_scene:
                "A new scene begins."
            """.Split('\n'),"game/story.rpy","test",rows,default);
        var options = rows.Where(CatalogChoice.IsChoice).ToArray();
        Assert.Equal(new[] { "Go left","Try again","Stop here","{color=#fff}????{/color}","Go right" },
            options.Select(r => r.Text));
        Assert.Equal(new[] { 2,6,6,2,2 }, options.Select(r => r.ChoiceMenu));
        Assert.Single(options.Select(r => r.StoryChapter).Distinct());
        Assert.True(CatalogChoice.Verbatim(options[3]));
        Assert.DoesNotContain(options, r => r.Text == "Which route?");
        Assert.NotEqual(options[0].StoryChapter, rows.Last().StoryChapter);
    }

    [Theory]
    [InlineData("menu", "Yes", "Yes", true)]
    [InlineData("menu", "No", "否", false)]
    [InlineData("menu", "{b}Refuse{/b} (cost)", "{b}Refuse{/b}（消耗）", true)]
    [InlineData("menu", "Press F", "Press F", false)]
    // Copied name drafts now have their own check, independent of the menu rule.
    [InlineData("name", "Wait", "Wait", true)]
    [InlineData("name", "V", "V", false)]
    [InlineData("ui", "Skip", "Skip", false)]
    public void CheckCopiedMachineChoices(string kind,string source,string translated,bool rejected)
    {
        Assert.Equal(rejected,TranslationCache.HasDefiniteDraftError("auto","zh-CN",kind,source,translated));
    }

    [Theory]
    [InlineData("Wait (Table happiness lose)", "等待（桌面快乐输）", "等待（该桌客人满意度下降）")]
    [InlineData("{b}Ask (client's happiness up){/b}", "{b}问问 (快乐起来){/b}", "{b}问问（顾客满意度上升）{/b}")]
    [InlineData("Ask (Lower table's happiness)", "询问（降低桌子幸福）", "询问（该桌客人满意度下降）")]
    [InlineData("Ask (Happiness)", "问问（幸福）", "问问（幸福）")]
    [InlineData("Go (Table happiness lose)", "走（-5）", "走（-5）")]
    [InlineData("Go (Table happiness lose)", "走（[value]）", "走（[value]）")]
    [InlineData("Go (Table happiness lose)", "走（{b}下降{/b}）", "走（{b}下降{/b}）")]
    public void OnlyUnambiguousChoiceConsequencesAreNormalized(string source,string value,string expected)
    {
        Assert.Equal(expected,GameGlossary.Correct("auto","zh-CN","menu",source,value));
        Assert.Equal(value,GameGlossary.Correct("auto","zh-CN","dialogue",source,value));
    }

    [Fact]
    public void ConfirmWidgetDoesNotStartAStoryChapter()
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines("""
            screen confirm(message, yes_action, no_action):
                frame:
                    label _(message)
                    textbutton _("Yes") action yes_action
                    textbutton _("No") action no_action
            """.Split('\n'),"game/screens.rpy","test",rows,default);
        Assert.Equal(new[] { "Yes","No" },rows.Select(r => r.Text));
        Assert.All(rows, r => {
            Assert.False(CatalogChoice.IsChoice(r));
            Assert.Equal(0,r.StoryChapter);
        });
    }
}
