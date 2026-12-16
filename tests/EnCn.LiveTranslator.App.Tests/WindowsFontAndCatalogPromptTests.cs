using EnCn.LiveTranslator.App;
namespace EnCn.LiveTranslator.App.Tests;
public sealed class WindowsFontAndCatalogPromptTests
{
    [Fact]
    public void HardLinesDoNotCrossReferenceAndDuplicateOtherFragments()
    {
        var source=RenPyTextProtector.Protect("{b}She has 3 apples, not 2.{/b}\n[player] has $10.");
        var plan=OfflineTextPlan.Create([new("x","ui",source.Text,ProtectedPlaceholderPrefix:source.PlaceholderPrefix,
            GameContext:new(Utterance:"She has 3 apples, not 2. has $10."))],useGamePrompt:true);
        Assert.All(plan.GameContexts,c=>Assert.Empty(c.Utterance));
    }
    [Theory]
    [InlineData("script")][InlineData("text")][InlineData("description")][InlineData("")]
    public void CatalogKindsKeepIdentityButUseSupportedModelDisplayRole(string kind)
    {
        var plan=OfflineTextPlan.Create([new("a",kind,"This is a complete sentence.")],multilingual:true,useGamePrompt:true);
        Assert.Equal("ui",Assert.Single(plan.GameContexts!).Kind);
        Assert.Equal("This is a complete sentence.",Assert.Single(plan.Texts));
    }
    [Theory]
    [InlineData("ja","Yu Gothic")][InlineData("ko","Malgun Gothic")][InlineData("zh-CN","Microsoft YaHei")][InlineData("ru","Segoe UI")]
    public void WindowsFontsUseTargetSpecificInstalledFaces(string target,string expected)
    {
        Assert.Equal(expected,WindowsFontResolver.Resolve(target).First().Family);
    }
}
