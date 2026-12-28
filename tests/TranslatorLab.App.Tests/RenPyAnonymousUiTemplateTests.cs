using TranslatorLab.App;
using TranslatorLab.Shared;

namespace TranslatorLab.App.Tests;

public sealed class RenPyAnonymousUiTemplateTests
{
    private const string Screen = "compiled-literal:sample.rpa!screens.rpyc:";

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("numbered-ui-");
        public string Path => root.FullName;
        public void Dispose() => root.Delete(recursive:true);
    }

    [Theory]
    [InlineData("{} likes", "{} 个赞")]
    [InlineData("Page {}", "第 {} 页")]
    [InlineData("Página {}", "第 {} 页")]
    [InlineData("Slot {}", "存档位 {}")]
    [InlineData("Save slot {}", "存档位 {}")]
    [InlineData("Chapter {}", "第 {} 章")]
    [InlineData("Scene {}", "场景 {}")]
    [InlineData("Episode {}", "第 {} 集")]
    [InlineData("Episode {} - {}", "第 {} 集 - {}")]
    [InlineData("{} / {} unlocked", "已解锁 {} / {}")]
    [InlineData("Could not check the latest version: {}", "无法检查最新版本：{}")]
    [InlineData("Could not start Patreon sign-in: {}", "无法启动 Patreon 登录：{}")]
    [InlineData("Could not verify Patreon access: {}", "无法验证 Patreon 访问权限：{}")]
    [InlineData("Download authorization failed: {}", "下载授权失败：{}")]
    [InlineData("DAY {}", "第 {} 天")]
    [InlineData("DAY {} · {}", "第 {} 天 · {}")]
    [InlineData("+{} more", "+{} 项")]
    [InlineData("THE LAST {} ARE KEPT", "保留最近 {} 条")]
    [InlineData("{} LINES", "{} 行")]
    public void NumberedScreenLabelsPreserveEverySlot(string source, string expected)
    {
        var masked = RenPyTextProtector.Protect(source, renPySyntax:true);
        Assert.All(masked.Tokens.Values, token => Assert.Equal("{}", token));
        Assert.True(CreatorReview.Safe(source, expected));
        var translated = RenPyTextProtector.Protect(expected, renPySyntax:true).Text;
        Assert.Equal(expected, RenPyTextProtector.Restore(translated, masked));
        Assert.Null(RenPyTextProtector.Restore(translated.Replace("__RPT_0000__", ""), masked));
        using var temp = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temp.Path,"test.json"),
            new RenPyNativeTranslationStore(Path.Combine(temp.Path,"game"),"auto","zh-CN"));
        Assert.True(cache.CanPublishChapterLine("auto","zh-CN","ui",Screen,source,expected));
        Assert.True(cache.TryGetEntry("auto","zh-CN","ui",Screen,source,out var hit));
        Assert.Equal(expected,hit.Text);
        Assert.Equal(1,cache.Count);
    }

    [Theory]
    [InlineData("auto","zh-CN","{} likes", "{} 个赞")]
    [InlineData("en","zh-TW","{} likes", "{} 個讚")]
    [InlineData("de","zh-CN","{} likes", null)]
    [InlineData("en","zh-CN","{} likes this", null)]
    [InlineData("en","zh-CN","{} likes {}", null)]
    [InlineData("en","zh-CN","{count} likes", null)]
    [InlineData("auto","zh-CN","Scene {}", "场景 {}")]
    [InlineData("en","zh-TW","SCENE {}", "場景 {}")]
    [InlineData("fr","zh-CN","Scene {}", null)]
    [InlineData("en","de","Scene {}", null)]
    [InlineData("auto","zh-CN","Scene {0}", null)]
    [InlineData("auto","zh-CN","Scene {}{}", null)]
    public async Task CountersResolveOnlyForSupportedLabels(string language,string target,string title,string? expected)
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path,"test.json");
        var store = new RenPyNativeTranslationStore(Path.Combine(temp.Path,"game"),language,target);
        var cache = new TranslationCache(path,store);
        var layer = RenPyNativeLanguageContext.Scope("","");
        Assert.False(cache.TryGet(language,target,"dialogue",layer,title,out _));
        Assert.Equal(expected != null,cache.TryGet(language,target,"ui",layer,title,out var value));
        if (expected == null) return;
        Assert.Equal(expected,value);
        Assert.True(RenPyTextProtector.HasSameRenPyControls(title,value));
        Assert.False(RenPyTextProtector.HasSameRenPyControls(title,value.Replace("{}","{0}")));
        await cache.SavePendingAsync(default);
        var loaded = new TranslationCache(path,store);
        Assert.True(loaded.TryGet(language,target,"ui",layer,title,out var saved));
        Assert.Equal(expected,saved);
    }

    [Theory]
    [InlineData("es","Página {}",true)]
    [InlineData("en","Página {}",false)]
    [InlineData("es","Page {}",false)]
    [InlineData("fr","Página {}",false)]
    [InlineData("auto","Página {0}",false)]
    public void PageLabelRespectsExplicitSource(string language, string text, bool hit)
    {
        using var temp = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temp.Path,"test.json"),
            new RenPyNativeTranslationStore(Path.Combine(temp.Path,"game"),language,"zh-CN"));
        Assert.Equal(hit,cache.TryGetEntry(language,"zh-CN","ui",Screen,text,out var value));
        if (hit) Assert.Equal("第 {} 页",value.Text);
        Assert.False(cache.TryGetEntry(language,"zh-CN","dialogue",Screen,text,out _));
    }

    [Theory]
    [InlineData("Página {}", "第 {0} 页")]
    [InlineData("Page {}", "页")]
    [InlineData("Page {}", "{}")]
    [InlineData("Page {}", "第 { } 页")]
    [InlineData("Page {}", "第 {0} 页")]
    [InlineData("Page {}", "第 {name} 页")]
    [InlineData("Page {}", "第 {:02d} 页")]
    [InlineData("Page {}", "第 {!r} 页")]
    [InlineData("Page {}", "第 {{}} 页")]
    [InlineData("Page {}", "第 {} 页}")]
    [InlineData("Page {}", "第 {} 页{nw}")]
    [InlineData("Page {}", "第 {} 页[player]")]
    [InlineData("Page {}", "第 {} 页{}")]
    [InlineData("Page {}", "第 “{}” 页")]
    [InlineData("Page {}", "第 {} 页 %s")]
    [InlineData("Page {}", "第 {} 页\n")]
    [InlineData("Episode {} - {}", "第 {} 集")]
    [InlineData("Episode {} - {}", "第 {} 集 / {}")]
    [InlineData("Episode {} - {}", "第 {}-{} 集 {}")]
    [InlineData("{} / {} unlocked", "已解锁 {} {} /")]
    [InlineData("{} / {} unlocked", "已解锁 {0} / {1}")]
    [InlineData("Could not start Patreon sign-in: {}", "登录失败{}")]
    [InlineData("Download authorization failed: {}", "下载授权失败：{}[x]")]
    [InlineData("Download authorization failed: {}", "下载授权失败：{{}}")]
    [InlineData("Episode {} - {name}", "第 {} 集 - {name}")]
    [InlineData("DAY {} · {}", "第 {} 天")]
    [InlineData("DAY {} · {}", "第 {} 天 {}")]
    [InlineData("DAY {} · {}", "第 {} 天 {} ·")]
    [InlineData("+{} more", "另有 {} 项")]
    [InlineData("_af_{}_{}_{}", "_af_{}_{}_{}")]
    [InlineData("quick-{}", "快速-{}")]
    [InlineData("version-{}-auto", "版本-{}-自动")]
    [InlineData("Found {} items", "找到 {} 个")]
    [InlineData("Open {}", "打开 {}")]
    [InlineData("{}", "{}")]
    [InlineData("{u}", "{}")]
    [InlineData("Page {0}", "第 {} 页")]
    public void InvalidOrUnrecognizedTemplateRemainsUnsafe(string source, string value)
    {
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source,value));
        Assert.False(CreatorReview.Safe(source,value));
    }

    [Fact]
    public async Task CompiledScreenUsesExactKeyAndKeepsExistingEdits()
    {
        using var temp = new TemporaryDirectory();
        var prior = GameLibrary.IsolatedRoot.Value;
        GameLibrary.IsolatedRoot.Value = Path.Combine(temp.Path,"library");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp.Path,"fixture")).FullName;
            var game = Directory.CreateDirectory(Path.Combine(root,"game")).FullName;
            var exe = Path.Combine(root,"Sample.exe");
            File.WriteAllText(exe,"fixture");
            File.WriteAllText(Path.Combine(game,"script.rpy"),"label start:" + "\n    return\n");
            var library = new GameLibrary(new GameInfo(GameEngineKind.RenPy,exe,root,game,"fixture"),default);
            Directory.CreateDirectory(library.Data);
            var cache = TranslationCache.OpenLibrary(library,"auto","zh-CN",default);
            var scope = RenPyNativeLanguageContext.Scope("",Screen);
            const string label = "Page {}";
            Assert.False(cache.TryGet("auto","zh-CN","dialogue",scope,label,out _));
            Assert.False(cache.TryGet("auto","zh-CN","ui",RenPyNativeLanguageContext.Scope("fr",Screen),label,out _));
            Assert.False(cache.TryGet("fr","zh-CN","ui",scope,label,out _));
            Assert.False(cache.TryGet("auto","de","ui",scope,label,out _));
            Assert.False(cache.TryGet("auto","zh-CN","ui",scope,"quick-{}",out _));
            Assert.False(cache.TryGet("auto","zh-CN","ui",scope,"{u}",out _));
            Assert.False(new TranslationCache(Path.Combine(temp.Path,"other.json")).TryGet("auto","zh-CN","ui",scope,label,out _));
            Assert.True(cache.TryGet("auto","zh-CN","ui",scope,label,out var value));
            Assert.Equal("第 {} 页",value);
            Assert.True(cache.Publish("auto","zh-CN","ui",Screen,label,"页码 {}",TranslationResultQuality.Curated,false).CandidateAccepted);
            await cache.SavePendingAsync(default);
            var reopened = TranslationCache.OpenLibrary(library,"auto","zh-CN",default);
            Assert.Equal(2,reopened.Count);
            Assert.True(reopened.TryGet("auto","zh-CN","ui",Screen,label,out var edited));
            Assert.Equal("页码 {}",edited);
            Assert.True(reopened.TryGetEntry("auto","zh-CN","ui",scope,label,out var recalled));
            Assert.Equal(value,recalled.Text);
            Assert.Equal(2,reopened.Count);
        }
        finally { GameLibrary.IsolatedRoot.Value = prior; }
    }
}
