using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerDecorationTests
{
    [Theory]
    [InlineData(@"\C[27]♥\C[0]\C[27]♥\C[0]\C[27]♥\C[0]")]
    [InlineData(@"\c[1]♫♪\c[0]\C[2]❤️\C[0]")]
    [InlineData(@"\C[12]☆☆★\c[0]")]
    public void RepeatedColourPairsAreOneLiteralAndRestoreExactly(string run)
    {
        var p = RenPyTextProtector.Protect("Ready " + run + " now!", rpgMakerSyntax: true);
        var marker = Assert.Single(p.Tokens);
        Assert.Equal(run, marker.Value);
        Assert.Equal("Ready " + marker.Key + " now!", p.Text);
        Assert.Equal("准备" + run + "好了！", RenPyTextProtector.Restore("准备" + marker.Key + "好了！", p));
        Assert.Null(RenPyTextProtector.Restore("准备好了！", p));
        Assert.Null(RenPyTextProtector.Restore("准备" + marker.Key + marker.Key + "好了！", p));
        Assert.DoesNotContain(run, RenPyTextProtector.Protect("Ready " + run, renPySyntax:true).Tokens.Values);
    }

    [Theory]
    [InlineData("La...♡ Do...♡", true)]
    [InlineData("La…♥♥ Fa…❤️", true)]
    [InlineData("I’m here ♡ Will you meet me in the garden...? ♡", false)]
    [InlineData("♡Ah...♡", false)]
    [InlineData("Ready♡ Let's start...♡", false)]
    [InlineData("La...♡♡", false)]
    [InlineData("La...♡", false)]
    [InlineData("♥ Travel ♥", false)]
    [InlineData("La...♬ Do...♪", false)]
    [InlineData("a...♡ b...♡ 1", false)]
    [InlineData(@"La...♡ \V[3]...♡", false)]
    [InlineData("あ...♡ い...♡", false)]
    [InlineData("file...♡/data...♡", false)]
    public void OnlyRepeatedUncolouredPausesUseLocalChapterMarkers(string source,bool expected)
    {
        var p=RenPyTextProtector.Protect(source,rpgMakerSyntax:true);
        Assert.Equal(expected,TranslationCoordinator.HasRpgPauseMarks(p));
        Assert.False(TranslationCoordinator.HasRpgPauseMarks(RenPyTextProtector.Protect(source,renPySyntax:true)));
        Assert.Equal(source,RenPyTextProtector.Restore(p.Text,p));
        if(expected)Assert.Empty(p.Tokens);
    }

    [Fact]
    public void DecorationsDoNotConsumeColouredWordsNamesOrVariables()
    {
        const string run = @"\C[2]♡\C[0]";
        const string source = @"\N<Anna>\C[2]Yes♥\C[0]" + run + @"\V[8]";
        var p = RenPyTextProtector.Protect(source, rpgMakerSyntax:true);
        Assert.Contains("Anna", p.Text);
        Assert.Contains("Yes♥", p.Text);
        Assert.Contains(run, p.Tokens.Values);
        Assert.Contains(@"\V[8]", p.Tokens.Values);
        Assert.Equal(source.Replace("Anna","安娜").Replace("Yes","好"),
            RenPyTextProtector.Restore(p.Text.Replace("Anna","安娜").Replace("Yes","好"),p));
    }

    [Theory]
    [InlineData(@"\C[99999]★\C[0]")]
    [InlineData(@"\C[27]★\C[1]")]
    [InlineData(@"\C[2]♥♥")]
    [InlineData(@"\C[2]♥ \C[0]")]
    public void AmbiguousOrUnclosedDecorationsStaySeparate(string value)
    {
        var p=RenPyTextProtector.Protect(value, rpgMakerSyntax:true);
        Assert.DoesNotContain(value,p.Tokens.Values);
        Assert.Equal(value,RenPyTextProtector.Restore(p.Text,p));
    }
}
