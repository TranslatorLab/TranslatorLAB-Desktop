using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class WebGameFilesTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("tl-web-").FullName;
    public WebGameFilesTests() => GameLibrary.IsolatedRoot.Value=Path.Combine(root,"Library");
    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value=null;
        Directory.Delete(root,true);
    }

    private string Put(string name,string text)
    {
        var path=Path.Combine(root,name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,text);
        return path;
    }

    private static string Read(WebGameFiles game,string relative,int status=200,string method="GET")
    {
        var reply=game.Open(new Uri(game.Entry,relative),method);
        using var input=new StreamReader(reply.Data);
        Assert.Equal(status,reply.Status);
        return input.ReadToEnd();
    }

    [Fact]
    public void EntryAndAssetsAreIsolatedAndChineseRendererIsRemovedOnlyInMemory()
    {
        const string html="""
            <html lang="zh-CN"><script src="./zh-data.js"></script><script src='zh-render.js'></script>
            <script src="game.js"></script><script src="local-live.js" data-release="demo"></script></html>
            """;
        var file=Put("Demo/index.html",html);
        Put("Demo/game.js","fixture");
        Put("Demo/zh-data.js","private");
        Put("Demo/saves/data.json","private");
        Put("Demo/server.js","private");
        var web=new WebGameFiles(file,true);
        var page=Read(web,"index.html?reload=1");
        Assert.Contains("lang=\"en\"",page);
        Assert.DoesNotContain("zh-data.js",page);
        Assert.DoesNotContain("zh-render.js",page);
        Assert.Contains("local-live.js",page);
        Assert.Contains("game.js",page);
        Assert.Equal(html,File.ReadAllText(file));
        Assert.Equal(html,Read(new WebGameFiles(file,false),"index.html"));
        Assert.Equal("fixture",Read(web,"game.js"));
        Assert.NotEqual(web.Origin,new WebGameFiles(Put("Other/index.html",html),true).Origin);
        foreach(var blocked in new[]{"https://example.invalid/game.js","server.js","zh-data.js","zh-render.js",
                    "saves/data.json","api/save-image","%2e%2e%2foutside.js","sub%5cfile.js","a%252fb.js","CON.js"})
            Assert.Empty(Read(web,blocked,403));
        Assert.Empty(Read(web,"game.js",403,"POST"));
        Assert.Empty(Read(web,"unknown.exe",404));
        Assert.Throws<InvalidDataException>(()=>new WebGameFiles("index.html",false));
    }

    [Theory]
    [InlineData("Load {player} {#1} %s","%s 载入 {#1} {player}",true)]
    [InlineData("Load {player} {player}","载入 {player}",false)]
    [InlineData("Room {#0}","房间 {#1}",false)]
    [InlineData("Save %d","保存 %s",false)]
    [InlineData("Open"," Open ",false)]
    [InlineData("Open","打开\0",false)]
    [InlineData("Open","打开 __RPT_0001__",false)]
    [InlineData("Open",null,false)]
    public void ValidatesVariableMultisetsAndRejectsIncompleteResults(string source,string? target,bool valid) =>
        Assert.Equal(valid,WebGameTranslation.Valid(source,target));

    [Fact]
    public void ProjectStoreRoundTripsBothHtmlExtensionsAndDisplaysIndexFolder()
    {
        var store=new GameProjectStore(Path.Combine(root,"projects.json"));
        var projects=store.Load().Projects.ToList();
        var main=Put("Forest/index.html","<button>Start</button>");
        var other=Put("Forest/Adventure.HTM","<button>Play</button>");
        var project=store.GetOrAdd(projects,main);
        Assert.Equal("Forest",project.DisplayName);
        Assert.Equal(project.Id,store.GetOrAdd(projects,main).Id);
        Assert.Equal("Adventure",store.GetOrAdd(projects,other).DisplayName);
        store.Save(projects);
        var reloaded=store.Load();
        Assert.Null(reloaded.Error);
        Assert.Equal(2,reloaded.Projects.Count);
        Assert.All(reloaded.Projects,p=>Assert.Equal(ProjectEngine.Html,ProjectEngineClassifier.Detect(p.ExecutablePath)));
        Assert.Equal(ProjectEngine.Unknown,ProjectEngineClassifier.Detect("https://example.invalid/play.html"));
    }

    [Fact]
    public async Task WebCacheRemovalLocksEveryLanguageAndPreservesBrowserAndGameFiles()
    {
        const string html="<html><body><button>Open menu</button></body></html>";
        var entry=Put("Forest/index.html",html);
        AppSettings Settings(string language)=>new(){GameExecutable=entry,SourceLanguage="en",TargetLanguage=language};
        string folder,browser;
        await using(var writer=WebGameTranslation.Open(Settings("zh-CN"),default))
        {
            folder=Path.GetDirectoryName(writer.Profile)!;
            browser=Put(Path.Combine(writer.Profile,"Default","save.json"),"keep");
            Assert.Throws<IOException>(()=>new GameLibrary.ProjectRemoval(entry));
            Assert.Throws<IOException>(()=>WebGameTranslation.Open(Settings("zh-CN"),default));
        }
        var cn=Put(Path.Combine(folder,"en-zh-CN.json"),"""{ "Open menu":"打开菜单" }""");
        var fr=Put(Path.Combine(folder,"en-fr.json"),"{}");
        var custom=Put(Path.Combine(folder,"custom.json"),"keep");
        await using(var existing=WebGameTranslation.Open(Settings("zh-CN"),default))
        {
            Assert.Equal("打开菜单",existing.Known["Open menu"]);
            Assert.Throws<IOException>(()=>new GameLibrary.ProjectRemoval(entry));
        }
        using(var removal=new GameLibrary.ProjectRemoval(entry))
        {
            Assert.True(removal.HasTranslations);
            Assert.Throws<IOException>(()=>WebGameTranslation.Open(Settings("ja"),default));
            removal.Confirm();
        }
        Assert.False(File.Exists(cn));
        Assert.False(File.Exists(fr));
        Assert.Equal("keep",File.ReadAllText(browser));
        Assert.Equal("keep",File.ReadAllText(custom));
        Assert.Equal(html,File.ReadAllText(entry));
        await using var clean=WebGameTranslation.Open(Settings("zh-CN"),default);
        Assert.Empty(clean.Known);
    }
}
