using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using EnCn.LiveTranslator.App;

internal static class CaptionPackProbe
{
    private static string Reply(string text)=>"模拟译文"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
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
            token.ThrowIfCancellationRequested();
            Requests+=items.Count;
            return Task.FromResult<IReadOnlyDictionary<string,string>>(items.ToDictionary(i=>i.Id,i=>Reply(i.Text)));
        }
    }

    internal static async Task<(int,object)> Verify(ICaptionSource game,string runtime,CancellationToken token)
    {
        var model=new Provider();
        CreatorBatch Batch()=>new(CreatorFormat.UnityCaptions,new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},model,new(),TextWriter.Null,null);
        using var first=new MemoryStream();
        int count=await CreatorCaptions.Write(game,first,"en","zh-CN",Batch(),token,runtime);
        first.Position=0;
        using var zip=new ZipArchive(first,ZipArchiveMode.Read);
        using var input=zip.GetEntry(CaptionLookup.FileName)!.Open();
        var table=new CaptionLookup(input);
        int exact=0,wrapped=0;
        foreach(var text in game.VisibleLines(token))
        {
            if(!RenPySourceLanguageLayer.IsCompatibleSourceText(text,"en"))continue;
            if(table.Translate(text)!=Reply(text))throw new InvalidDataException("Exact caption changed.");
            exact++;
            if(text.Contains(' '))
            {
                if(table.Translate(text.Replace(' ','\n'))!=Reply(text))throw new InvalidDataException("Wrap mismatch.");
                wrapped++;
            }
        }
        using(var program=zip.GetEntry(CreatorCaptions.Viewer)!.Open())
        using(var trusted=File.OpenRead(Path.Combine(runtime,CreatorCaptions.Viewer)))
            if(!SHA256.HashData(program).SequenceEqual(SHA256.HashData(trusted)))throw new InvalidDataException();
        int requests=model.Requests;
        using var next=new MemoryStream();
        var again=await CreatorCaptions.Write(game,next,"en","zh-CN",Batch(),token,runtime,zip);
        if(count!=table.Count || count!=exact || count!=again || requests!=model.Requests)
            throw new InvalidDataException("Caption pack count mismatch.");
        return(count,new{exact,wrapped,again,requests,replayRequests=model.Requests-requests});
    }

    // Only the installed container signature is real. No image, resource text or game code is read.
    internal static async Task<(int,object)> VerifyScreen(CaptionRoute route,string viewer,CancellationToken token)
    {
        var draft=new ScreenCaptionDraft(route.Label,"en","zh-CN");
        draft.Observe("Open the door","开门");
        draft.Observe("Open\nthe door","另一个译文");
        draft.Observe("Return to the village","返回村庄");
        draft.Observe("Private window","私人信息");
        draft.Rows.Last().Include=false;
        using var output=new MemoryStream();
        var written=await draft.Write(output,viewer,token);
        output.Position=0;
        using var zip=new ZipArchive(output,ZipArchiveMode.Read);
        var next=new ScreenCaptionDraft(route.Label,"en","zh-CN");
        await next.Import(zip,token);
        using var input=zip.GetEntry(CaptionLookup.FileName)!.Open();
        var lookup=new CaptionLookup(input);
        if(written!=2 || next.Lookup("Open the door")!="开门" || next.Lookup("Private window")!=null ||
            lookup.Translate("Return to\nthe village")!="返回村庄" || lookup.Translate("Private window")!="Private window")
            throw new InvalidDataException();
        using var program=zip.GetEntry(CreatorCaptions.Viewer)!.Open();
        using var trusted=File.OpenRead(Path.Combine(viewer,CreatorCaptions.Viewer));
        if(!SHA256.HashData(program).SequenceEqual(SHA256.HashData(trusted)))throw new InvalidDataException();
        return (written,new{synthetic=true,readback=lookup.Count,reused=next.Rows.Count,excluded=1});
    }
}
