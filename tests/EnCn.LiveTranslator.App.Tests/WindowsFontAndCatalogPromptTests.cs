using EnCn.LiveTranslator.App;
namespace EnCn.LiveTranslator.App.Tests;
public sealed class WindowsFontAndCatalogPromptTests
{
    [Theory]
    [InlineData("hi-IN","Nirmala.ttc")][InlineData("gu","Nirmala.ttf")]
    [InlineData("km","LeelawUI.ttf")][InlineData("bo","himalaya.ttf")][InlineData("my","mmrtext.ttf")]
    public void RegionalFontsRequireAnInstalledFile(string tag,string file)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, "segoeui.ttf"), []);
            Assert.Equal("segoeui.ttf", WindowsFontResolver.Resolve(tag, directory.FullName).First().FileName);
            File.WriteAllBytes(Path.Combine(directory.FullName, file), []);
            Assert.Equal(file, WindowsFontResolver.Resolve(tag, directory.FullName).First().FileName);
        }
        finally { directory.Delete(true); }
    }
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
