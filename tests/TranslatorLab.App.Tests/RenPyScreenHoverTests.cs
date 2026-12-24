namespace TranslatorLab.App.Tests;

public sealed class RenPyScreenHoverTests
{
    private static List<CatalogEntry> Read(string script)
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(script.Split('\n'),"game/screens.rpy","test",rows,default);
        return rows;
    }

    [Fact]
    public void SeparateHoverCaptionStaysUiInACalledChoiceScreen()
    {
        const string caption = "{size=+4}{color=#123ABC}Ask [friend] for help{/color}{/size}";
        var result = Read($$"""
            label start:
                call screen routes
            screen routes():
                imagebutton:
                    xpos 100 idle "icons/ask.png" hover "icons/ask_lit.png" action [Return("ask_friend"), SetVariable("tip", "")]
                    hovered SetVariable("tip", "{{caption}}")
                    unhovered SetVariable("tip", "")
                if tip:
                    text tip xpos 1920 yalign 0.9 xanchor 1.0
            """);
        var row = Assert.Single(result);
        Assert.Equal("ui",row.Kind);
        Assert.Equal("screen:routes",row.Context);
        Assert.Equal("line:6",row.Node);
        Assert.Equal(0,row.StoryChapter);
        Assert.Equal(caption,row.Text);
    }

    [Theory]
    [InlineData("{size=[font_size]}{color=#abc}Review [name] notes{/color}{/size}")]
    [InlineData("{size=[font_size]}{color=#123abc}Review [name] notes/color}{/size}")]
    [InlineData("{size=+2}{color=#fff}Choose a route{/size}")]
    [InlineData("Look at map")]
    public void DisplayBeforeButtonsPreservesLiteralFormattingAndNeverEmitsActionArguments(string caption)
    {
        var row = Assert.Single(Read($$"""
            screen travel():
                text tip xalign 0.5
                imagebutton:
                    idle "icons/map.webp"
                    hovered SetVariable('tip', '{{caption}}')
                    unhovered SetVariable('tip', '') action Return('route_marker')
            """));
        Assert.Equal("ui",row.Kind);
        Assert.Equal(caption,row.Text);
        Assert.Equal("line:5",row.Node);
    }

    [Theory]
    [InlineData("default tip = \"\"")]
    [InlineData("init:\n    default tip = \"\"")]
    public void ExplicitSharedStoreStringCanBeRenderedInAnotherOverlayInTheSameFile(string declaration)
    {
        var rows = Read(declaration + "\n" + """
            screen buttons():
                imagebutton:
                    hovered SetVariable("tip", "Change view")
                    unhovered SetVariable("tip", "")
            screen panel():
                if tip:
                    text tip
            screen duplicate_view():
                text tip
            """);
        var row = Assert.Single(rows);
        Assert.Equal("Change view",row.Text);
        Assert.Equal("screen:buttons",row.Context);
        Assert.Equal("ui",row.Kind);
    }

    [Theory]
    [InlineData("icons/next.png")]
    [InlineData("{b}folder/icon.png{/b}")]
    [InlineData("https://example.invalid")]
    [InlineData("route_marker")]
    [InlineData("{b}[name]{/b}")]
    [InlineData("Try [run()]")]
    [InlineData("{a=jump:debug}Switch routes{/a}")]
    [InlineData("{size=[lookup()]}Map{/size}")]
    [InlineData("Unmatched {/color}")]
    [InlineData("{size=+3}Missing opening color/color}{/size}")]
    [InlineData("{size=+3}{color=#fff}images/file.png/color}{/size}")]
    [InlineData("  ")]
    public void RejectsPathsExpressionsTechnicalKeysAndEmptyLabels(string value)
    {
        Assert.Empty(Read($$"""
            screen travel():
                imagebutton:
                    hovered SetVariable("tip", "{{value}}")
                    unhovered SetVariable("tip", "")
                text tip
            """));
    }

    [Fact]
    public void DifferentSinksIncompleteBindingsAndStoryActionsCannotSeedCaptions()
    {
        var rows = Read("""
            label test:
                $ tip = "Ordinary script variable."
            screen first():
                imagebutton:
                    hovered SetVariable("tip", "Undisplayed hint")
                    unhovered SetVariable("tip", "")
                text tip + prefix
            screen second():
                text tip
                imagebutton:
                    hovered SetVariable("tip", "Wrong reset variable")
                    unhovered SetVariable("target", "")
                imagebutton:
                    hovered SetVariable("tip", "Nonempty reset")
                    unhovered SetVariable("tip", "other")
                imagebutton:
                    hovered SetVariable("tip", "Expression " + name)
                    unhovered SetVariable("tip", "")
                imagebutton:
                    hovered SetVariable("tip", "No matching reset")
                imagebutton:
                    unhovered SetVariable("tip", "")
                hovered SetVariable("tip", "No button")
                unhovered SetVariable("tip", "")
            """);
        Assert.Empty(rows);
    }
}
