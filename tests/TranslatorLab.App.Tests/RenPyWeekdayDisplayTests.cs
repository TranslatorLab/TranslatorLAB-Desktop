namespace TranslatorLab.App.Tests;

public sealed class RenPyWeekdayDisplayTests
{
    private const string Values = """
        ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"]
        """;
    private const string Index = "store.dayname = daynames[(store.day - 1) % 7]";
    private const string Display = """
        screen calendar():
            text "{b}{size=-18}{alpha=1}{color=ffffff}[dayname]{/color}{/alpha}{/size}{/b}":
                xpos 40
        """;

    private static CatalogEntry[] Read(string script)
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(script.Split('\n'),"game/story.rpy","fixture",rows,default);
        return rows.Where(r=>r.Context=="screen:substitute").ToArray();
    }

    [Fact]
    public void AStoreCalendarPreservesTheExactWrapperAndScreenLocationAcrossFiles()
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        var rows = new List<CatalogEntry>();
        void Scan(string file,string script) =>
            GameTextCatalogScanner.ScanRenPyLines(script.Split('\n'),file,"fixture",rows,default,characterScope:scope);
        Scan("game/panel.rpy",Display);
        Scan("game/config.rpy","default dayname = 'Monday'\ndefine daynames = "+Values);
        Scan("game/calendar.rpy","init -1 python:\n    daynames = "+Values+"\n    def change_day():\n        "+Index);
        var displays = new List<(string Text,string File,int Line)>();
        scope.ResolveScreenAlternatives((text,file,line)=>displays.Add((text,file,line)),default);
        Assert.Equal(7,displays.Count);
        Assert.All(displays,row=>
        {
            Assert.Equal("game/panel.rpy",row.File);
            Assert.Equal(2,row.Line);
        });
        Assert.Equal("{b}{size=-18}{alpha=1}{color=ffffff}Monday{/color}{/alpha}{/size}{/b}",displays[0].Text);
        Assert.Equal("{b}{size=-18}{alpha=1}{color=ffffff}Sunday{/color}{/alpha}{/size}{/b}",displays[6].Text);
    }

    [Fact]
    public void PlainScreenDayNamesAreTypedAsInterfaceNotStoryOrPeople()
    {
        var actual = Read($"define daynames = {Values}\nlabel start:\n    $ dayname = daynames[(day-1)%7]\nscreen panel():\n    text \"[dayname]\"");
        Assert.Equal(7,actual.Length);
        Assert.All(actual,row=>Assert.True(row.Kind=="ui" && row.StoryChapter==0));
        Assert.Contains(actual,row=>row.Text=="Wednesday");
    }

    [Fact]
    public void DoNotEnumerateInputStoreDataOrUnprovenBindings()
    {
        const string assignment = "init python:\n    "+Index;
        const string declarations = "define daynames = "+Values;
        Assert.Empty(Read(declarations+"\n"+Display));
        Assert.Empty(Read(assignment+"\n"+Display));
        Assert.Empty(Read(declarations.Replace("Tuesday","Player")+"\n"+assignment+"\n"+Display));
        Assert.Empty(Read(declarations+"\n"+assignment.Replace("store.day - 1","player.choice")+"\n"+Display));
        Assert.Empty(Read(declarations+"\n"+assignment+"\n    store.dayname = renpy.input('Prompt')\n"+Display));
        Assert.Empty(Read(declarations+"\n"+assignment+"\nlabel start:\n    tina \"[dayname]\""));
    }

    [Theory]
    [InlineData("[player_name]")]
    [InlineData("[dayname!t]")]
    [InlineData("[dayname][player]")]
    [InlineData("Day: [dayname]")]
    [InlineData("{a=jump:target}[dayname]{/a}")]
    [InlineData("{b}[dayname]{/i}")]
    public void OnlyOneLiteralStyledDaynameIsEligible(string template)
    {
        var inputs = $"define daynames = {Values}\ninit python:\n    {Index}\n";
        Assert.Empty(Read(inputs+Display.Replace("[dayname]",template)));
    }
}
