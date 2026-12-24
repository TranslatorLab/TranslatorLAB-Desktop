namespace TranslatorLab.App.Tests;

public sealed class RenPyFormattedStatTests
{
    [Fact]
    public void OnlyTheVisibleFormatIsCataloguedInTheInterfaceGroup()
    {
        var rows = new List<CatalogEntry>();
        const string screen = """
            screen profile():
                text "Height: {}".format(profile["height"]):
                    size 18
                text "Day %d of %d" % (day, total)
                text "{} likes · {} comments".format(count(item["likes"]),len(item["comments"]))
                text "{}.mp3".format(track)
                text "Location: {}".format(location) + suffix
                text "{}".format(private_id)
                text "Wrong {} {}".format(one)
            """;
        GameTextCatalogScanner.ScanRenPyLines(screen.Split('\n'),"game/profile.rpy","fixture",rows,default);
        Assert.Equal(new[]{"Height: {0}","Day {0} of {1}","{0} likes · {1} comments"},rows.Select(r=>r.Text));
        Assert.All(rows,r=>Assert.Equal("ui",r.Kind));
    }

    [Fact]
    public void FractionIsAcceptedOnlyInExplicitScreenContext()
    {
        const string display = "\"Progress:[count()]/3\"";
        Assert.False(GameTextCatalogScanner.TryReadWholeRenPyStringLiteral(display,out _));
        Assert.True(GameTextCatalogScanner.TryReadWholeRenPyStringLiteral(display,out var label,screenDisplay:true));
        Assert.Equal("Progress:[count()]/3",label);
        Assert.False(GameTextCatalogScanner.TryReadWholeRenPyStringLiteral("\"Pictures:[count()]/art.png\"",out _,screenDisplay:true));
        Assert.False(GameTextCatalogScanner.TryReadWholeRenPyStringLiteral("\"[count()]/3\"",out _,screenDisplay:true));
    }

    [Theory]
    [InlineData("\"Age: {}\".format(hero.age)","Age: {0}")]
    [InlineData("\"{}  •  Age {}\".format(hero.role or \"Other\", hero.age)","{0}  •  Age {1}")]
    [InlineData("\"Day %d of %d\" % (day, total)","Day {0} of {1}")]
    [InlineData("\"{} .png\".format(name)",null)]
    [InlineData("\"Level {}\".format(*unknown)",null)]
    [InlineData("\"Level {}\".format(level) or another()",null)]
    [InlineData("\"Age: {}\".format(x)\npass",null)]
    [InlineData("\"{color=red}Value: {}{/color}\".format(x)",null)]
    public void CompiledStatsAreInertAndUseNumericTemplateKeys(string source,string? expected) =>
        Assert.Equal(expected,RenPySourceReader.CompiledStatFormat(source,default));
}
