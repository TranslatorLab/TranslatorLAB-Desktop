using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using EnCn.LiveTranslator.App;

internal static class MonoProbe
{
    private sealed class Provider:ITranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"test";
        public int MaximumBatchItems=>30;
        public long MaximumBatchUtf8Bytes=>12000;
        public int Requests;
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            Requests+=items.Count;
            return Task.FromResult<IReadOnlyDictionary<string,string>>(items.ToDictionary(i=>i.Id,i=>"模拟译文 "+i.Text));
        }
    }

    internal static async Task<(int,object)> Verify(GameInfo game,string runtime,CancellationToken token)
    {
        // TL_MATRIX_MONO must point at our own trusted build, never the game.
        if(!Path.IsPathFullyQualified(runtime) || GameLibrary.Inside(game.RootDirectory,runtime))throw new InvalidDataException();
        var dll=Path.Combine(runtime,"BepInEx","plugins",UnityLoaderInstaller.PluginName);
        var type=Assembly.Load(File.ReadAllBytes(dll)).GetType("EnCn.LiveTranslator.UnityPlugin.CacheStore")!;
        var read=type.GetMethod("ReadStandalone",BindingFlags.Static|BindingFlags.NonPublic)!;
        var get=type.GetMethods().Single(m=>m.Name=="TryGet" && m.GetParameters().Length==4);
        var rows=new GameTextCatalogScanner().UnityProject(game,token);
        var model=new Provider();
        CreatorBatch NewBatch()=>new(CreatorFormat.UnityMono,new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},model,new(),TextWriter.Null,null);
        using var first=new MemoryStream();
        int count=await CreatorUnity.Write(game,rows,first,"en","zh-CN",NewBatch(),token,runtime);
        first.Position=0;
        using var zip=new ZipArchive(first,ZipArchiveMode.Read);
        using var input=zip.GetEntry(CreatorUnity.Table)!.Open();
        using var table=new MemoryStream();
        input.CopyTo(table);
        table.Position=0;
        var args=new object?[]{table,Path.GetFileName(game.DataDirectory),null,null};
        var store=read.Invoke(null,args)??throw new InvalidDataException("Plugin did not load table.");
        if(!Equals(args[2],"en")||!Equals(args[3],"zh-CN"))throw new InvalidDataException();
        table.Position=0;
        using var doc=JsonDocument.Parse(table);
        int checkedKeys=0;
        foreach(var row in doc.RootElement.GetProperty("entries").EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            var text=row.Name.Split('\u001e').Last();
            object?[] request={"ui","test",text,null};
            if(!Equals(get.Invoke(store,request),true) || !Equals(request[3],row.Value.GetString()))
                throw new InvalidDataException("Missing offline entry.");
            checkedKeys++;
        }
        var requests=model.Requests;
        using var next=new MemoryStream();
        int reused=await CreatorUnity.Write(game,rows,next,"en","zh-CN",NewBatch(),token,runtime,zip);
        if(reused!=count || checkedKeys!=count || requests!=model.Requests)throw new InvalidDataException("Incomplete replay.");
        return(count,new{checkedKeys,reused,requests,files=zip.Entries.Count,loader=zip.GetEntry("winhttp.dll")!=null});
    }
}
