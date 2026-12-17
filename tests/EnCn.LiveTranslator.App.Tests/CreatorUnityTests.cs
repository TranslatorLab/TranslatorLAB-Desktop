using System.IO.Compression;
using System.Text.Json;
using EnCn.LiveTranslator.UnityPlugin;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorUnityTests : IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("mono-pack-");
    public void Dispose()=>root.Delete(true);

    private sealed class Provider:ITranslationProvider
    {
        public string DisplayName=>"fixture";
        public readonly List<string> Sent=[];
        public TimeSpan MinimumRequestInterval(AppSettings cfg)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings cfg,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            Sent.AddRange(items.Select(i=>i.Text));
            return Task.FromResult<IReadOnlyDictionary<string,string>>(items.ToDictionary(i=>i.Id,i=>"翻译"+i.Text));
        }
    }
    private static CatalogEntry Line(string text)=>new("ui",text,"scene","unpublished.asset","private");
    private static CreatorBatch Batch(Provider provider)=>new(CreatorFormat.UnityMono,new(),provider,new(),TextWriter.Null,null);
    private GameInfo Game()=>new(GameEngineKind.UnityMono,"example.exe",root.FullName,"Example_Data","test");
    private string Runtime()
    {
        string path=root.CreateSubdirectory("trusted").FullName;
        foreach(string file in UnityLoaderInstaller.ExportFiles(true))
        {
            string output=Path.Combine(path,file);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output,"fixture");
        }
        File.WriteAllText(Path.Combine(path,"BepInEx/plugins/Unknown.dll"),"unrelated");
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MonoUsesOnlyWhitelistedRuntimeAndRebuildsNewTable(bool hasLoader)
    {
        var game=Game();
        if(hasLoader)root.CreateSubdirectory("BepInEx");
        var folder=Runtime();
        var model=new Provider();
        using var first=new MemoryStream();
        var rows=new[]{Line("Look at the sky."),Line("Find {player} now."),Line("Look at the sky."),Line("https://example.org")};
        Assert.Equal(2,await CreatorUnity.Write(game,rows,first,"en","zh-CN",Batch(model),default,folder));
        Assert.DoesNotContain(model.Sent,t=>t.Contains("player")||t.Contains("example.org"));
        first.Position=0;
        using var zip=new ZipArchive(first,ZipArchiveMode.Read);
        Assert.Equal(!hasLoader,zip.GetEntry("winhttp.dll")!=null);
        Assert.Null(zip.GetEntry("BepInEx/plugins/Unknown.dll"));
        Assert.NotNull(zip.GetEntry("BepInEx/plugins/"+UnityLoaderInstaller.PluginName));
        model.Sent.Clear();
        using var second=new MemoryStream();
        Assert.Equal(2,await CreatorUnity.Write(game,[rows[1],Line("Follow the trail.")],second,
            "en","zh-CN",Batch(model),default,folder,zip));
        Assert.Equal("Follow the trail.",Assert.Single(model.Sent));
        second.Position=0;
        using var result=new ZipArchive(second,ZipArchiveMode.Read);
        using var stream=result.GetEntry(CreatorUnity.Table)!.Open();
        using var doc=JsonDocument.Parse(stream);
        var entries=doc.RootElement.GetProperty("entries");
        Assert.Equal(2,entries.EnumerateObject().Count());
        Assert.Equal("翻译Find {player} now.",entries.GetProperty("en\u001ezh-CN\u001edialogue\u001eFind {player} now.").GetString());
        Assert.DoesNotContain("unpublished",doc.RootElement.GetRawText());
        Assert.DoesNotContain("Look at",doc.RootElement.GetRawText());
        using var invalid=new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorUnity.Write(game with { DataDirectory="Other_Data" },
            rows,invalid,"en","zh-CN",Batch(model),default,folder,zip));
        Assert.Equal(0,invalid.Length);
    }

    [Fact]
    public async Task UnsupportedBackendCannotEmitMonoRuntime()
    {
        using var output=new MemoryStream();
        var model=new Provider();
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorUnity.Write(Game() with { Engine=GameEngineKind.UnityIl2Cpp },
            [Line("Hello there.")],output,"en","zh-CN",Batch(model),default,Runtime()));
        Assert.Empty(model.Sent);
        Assert.Equal(0,output.Length);
    }

    [Fact]
    public void OfflineBridgeDoesNotStartOrEnqueueNetworkMessages()
    {
        var network=new NetworkBridge(0);
        network.Start();
        network.Send(new WireMessage{Text="fixture"});
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        Assert.Null(typeof(NetworkBridge).GetField("_thread",flags)!.GetValue(network));
        Assert.Empty((System.Collections.IEnumerable)typeof(NetworkBridge).GetField("_outbound",flags)!.GetValue(network)!);
        network.Stop();
    }
}
