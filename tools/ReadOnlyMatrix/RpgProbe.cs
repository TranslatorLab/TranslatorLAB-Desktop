using EnCn.LiveTranslator.App;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

internal static class RpgProbe
{
    private sealed class Model:ITranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"matrix";
        public int MaximumBatchItems=>30;
        public long MaximumBatchUtf8Bytes=>12000;
        public int Calls,Requests;
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(items.Count>30 || items.Count>1 && items.Sum(i=>Encoding.UTF8.GetByteCount(i.Text))>12000)
                throw new InvalidDataException();
            Calls++;
            Requests+=items.Count;
            return Task.FromResult<IReadOnlyDictionary<string,string>>(
                items.Reverse().ToDictionary(i=>i.Id,i=>Translation(i.Text)));
        }
    }

    // Distinct replies reveal order errors, without persisting source strings.
    private static string Translation(string text)=>"模拟译文"+Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    // Independently walk event command lists in the input and decoded ZIP.
    // Verify the provider sees only prose, never a delay or a bracket.
    private static IEnumerable<string> Messages(JsonNode? node)
    {
        if(node is JsonArray array)
        {
            foreach(var item in array)
                foreach(var message in Messages(item))yield return message;
        }
        else if(node is JsonObject obj)
        {
            if(obj["code"] is JsonValue code && code.TryGetValue<int>(out var n) && n is 401 or 405 &&
               obj["parameters"] is JsonArray {Count:>0} args && args[0] is JsonValue value &&
               value.TryGetValue<string>(out var line))yield return line;
            foreach(var key in new[]{"events","pages","list"})
                if(obj[key] is JsonArray children)
                    foreach(var message in Messages(children))yield return message;
        }
    }

    // Remove just the allowed edits from a copy. The complete remainder
    // (including rewards, progress and scripts) must equal the original.
    private static (int Titles,int Descriptions,int Steps) CheckQuests(JsonNode source,JsonNode? exported)
    {
        if(source is not JsonArray before || exported?.DeepClone() is not JsonArray copy ||
            copy.Count!=before.Count)throw new InvalidDataException();
        int titles=0,descriptions=0,steps=0;
        for(int i=1;i<before.Count;i++)
        {
            if(before[i] is not JsonObject row || copy[i] is not JsonObject result)continue;
            foreach(var field in new[]{"name","desc"})
            {
                if(JsonNode.DeepEquals(row[field],result[field]))continue;
                CheckText(row[field],result[field]);
                if(field=="name")titles++;else descriptions++;
                result[field]=row[field]?.DeepClone();
            }
            if(row["steps"] is not JsonArray oldSteps || result["steps"] is not JsonArray newSteps)continue;
            for(int j=0;j<oldSteps.Count;j++)
            {
                if(oldSteps[j] is not JsonArray {Count:7} a || newSteps[j] is not JsonArray {Count:7} b ||
                   JsonNode.DeepEquals(a[0],b[0]))continue;
                CheckText(a[0],b[0]);
                b[0]=a[0]?.DeepClone();
                steps++;
            }
        }
        if(!JsonNode.DeepEquals(before,copy))throw new InvalidDataException("Unrelated quest data changed.");
        return (titles,descriptions,steps);

        static void CheckText(JsonNode? old,JsonNode? current)
        {
            var text=old!.GetValue<string>().Trim();
            if(text.Length==0 || text.StartsWith('<') && text.EndsWith('>') ||
               !current!.GetValue<string>().Contains("模拟译文",StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected quest translation.");
        }
    }

    internal static async Task<(int,object)> Verify(string root,CancellationToken token)
    {
        var model=new Model();
        var batch=new CreatorBatch(CreatorFormat.RpgMaker,new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},
            model,new(),TextWriter.Null,null);
        using var output=new MemoryStream();
        var first=new RpgMakerReuse("en","zh-CN");
        int changes=await CreatorRpgMaker.WriteAsync(root,output,batch,token,first);
        output.Position=0;
        using var zip=new ZipArchive(output,ZipArchiveMode.Read);
        var second=new RpgMakerReuse("en","zh-CN");
        second.Load(zip,token);
        var replayModel=new Model();
        var replayBatch=new CreatorBatch(CreatorFormat.RpgMaker,new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},
            replayModel,new(),TextWriter.Null,null);
        using var replay=new MemoryStream();
        int again=await CreatorRpgMaker.WriteAsync(root,replay,replayBatch,token,second);
        replay.Position=0;
        using var replayZip=new ZipArchive(replay,ZipArchiveMode.Read);
        if(again!=changes || replayZip.Entries.Count!=zip.Entries.Count ||
           first.Omitted==0 && replayModel.Requests!=0)throw new InvalidDataException("Incomplete RPG Maker reuse.");
        var expected=new CreatorRpgMaker.Worker((text,_)=>Task.FromResult(Translation(text)),token);
        int matched=0,narration=0,blocked=0;
        int questTitles=0,questDescriptions=0,questSteps=0;
        foreach(var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if(entry.FullName is "TranslatorLAB-report.txt" or RpgMakerReuse.Entry)continue;
            using(var a=entry.Open())
            using(var b=replayZip.GetEntry(entry.FullName)!.Open())
                if(!System.Security.Cryptography.SHA256.HashData(a).SequenceEqual(System.Security.Cryptography.SHA256.HashData(b)))
                    throw new InvalidDataException("Replayed table differs from original export.");
            if(!entry.FullName.StartsWith("www/data/",StringComparison.Ordinal) &&
               !entry.FullName.StartsWith("data/",StringComparison.Ordinal))throw new InvalidDataException();
            if(entry.FullName.Contains("..") || entry.FullName.Contains('\\'))throw new InvalidDataException();
            using var file=File.OpenRead(Path.Combine(root,entry.FullName));
            var json=JsonNode.Parse(file)!;
            using var decoded=entry.Open();
            var exported=JsonNode.Parse(decoded);
            if(entry.Name.Equals("Quests.json",StringComparison.OrdinalIgnoreCase))
                (questTitles,questDescriptions,questSteps)=CheckQuests(json,exported);
            var original=Messages(json).ToArray();
            var revised=Messages(exported).ToArray();
            if(revised.Length!=original.Length)throw new InvalidDataException();
            for(int i=0;i<original.Length;i++)
            {
                var source=original[i];
                if(!RpgMakerTextSyntax.TryNarration(source,out int left,out int right))continue;
                string body=source[left..right];
                var item=RenPyTextProtector.Protect(source,rpgMakerSyntax:true);
                var plan=OfflineTextPlan.Create([new("m","dialogue",item.Text,ProtectedPlaceholderPrefix:item.PlaceholderPrefix)],
                    sourceLanguage:"en",targetLanguage:"zh-CN");
                if(plan.Texts.Count!=1 || plan.Texts[0]!=body)throw new InvalidDataException("Incorrect model input.");
                var restored=plan.Restore([Translation(body)])["m"];
                if(source[..left]+Translation(body)+source[right..]!=revised[i] ||
                    RenPyTextProtector.Restore(restored,item)!=revised[i])throw new InvalidDataException("Incorrect frame.");
                narration++;
                if(RenPyTextProtector.Restore(restored.Replace(Translation(body),"]bad["),item)!=null)
                    throw new InvalidDataException("Unexpected bracket accepted.");
                blocked++;
            }
            await expected.Process(Path.GetFileNameWithoutExtension(entry.Name),json);
            if(!JsonNode.DeepEquals(json,exported))throw new InvalidDataException();
            matched++;
        }
        if(expected.Count!=changes || matched==0)throw new InvalidDataException();
        return (changes,new{calls=model.Calls,requests=model.Requests,files=matched,fields=changes,narration,blocked,questTitles,questDescriptions,questSteps,second.Reused,first.Omitted,replayRequests=replayModel.Requests});
    }
}
