namespace TranslatorLab.App.Tests;

public class ControlOnlyInterfaceTests
{
    [Theory]
    [InlineData("[hero]")]
    [InlineData("{b}[score]{/b} / [max_score]")]
    [InlineData("$[cash]...")]
    [InlineData("{image=star.png} [progress]%")]
    public void OnlyRenPyInterfaceControlsAreExcludedFromModelWork(string text)
    {
        var entry = new CatalogEntry("ui",text,"screen","game/screens.rpy","line:1");
        var admission = new CatalogAdmission(true);
        Assert.False(admission.Admit(entry,text));
        Assert.True(admission.Admit(entry with { Kind="dialogue" },text));
        Assert.True(new CatalogAdmission(false).Admit(entry,text));
    }

    [Theory]
    [InlineData("Score [score]")]
    [InlineData("{b}Name{/b}")]
    [InlineData("[score] points")]
    [InlineData("[score] 金币")]
    [InlineData("{color=#abc}[broken")]
    [InlineData("Press [[R]")]
    public void KeepLiteralLabelsAndNeverSilentlyAcceptDamagedControls(string text)
    {
        Assert.False(RenPyTextProtector.DisplayControlOnly(text));
    }
}
