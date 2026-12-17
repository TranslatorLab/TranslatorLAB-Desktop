using EnCn.LiveTranslator.App;
using Microsoft.VisualBasic.FileIO;
using System.IO.Compression;
using System.Text;

// Independent readback on the known English fixture. No project data leaves RAM.
internal static class GodotProbe
{
    private sealed class Model:ITranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"matrix";
        public int MaximumBatchItems=>30;
        public long MaximumBatchUtf8Bytes=>12000;
        public int Calls,Requests,Masked;
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(items.Count>MaximumBatchItems || items.Count>1 && items.Sum(x=>Encoding.UTF8.GetByteCount(x.Text))>MaximumBatchUtf8Bytes)
                throw new InvalidDataException("CSV capacity exceeded.");
            Calls++;
            Requests+=items.Count;
            Masked+=items.Count(i=>i.ProtectedPlaceholderPrefix!="");
            var plan=OfflineTextPlan.Create(items,sourceLanguage:"en",targetLanguage:"de");
            if(plan.Texts.Any(t=>t.Contains("__RPT_",StringComparison.Ordinal)))
                throw new InvalidDataException("CSV marker escaped into model.");
            return Task.FromResult<IReadOnlyDictionary<string,string>>(items.ToDictionary(i=>i.Id,i=>"Simulation "+i.Text.Trim()));
        }
    }

    internal static async Task<object> VerifyBatch(string input,ZipArchive original,int expected,CancellationToken token)
    {
        var model=new Model();
        var batch=new CreatorBatch(CreatorFormat.Csv,new(),model,new(),TextWriter.Null,null);
        using var data=new MemoryStream();
        var count=await CreatorCsv.ExportToStreamAsync(input,data,"en","de",batch.Translate,token,batch);
        data.Position=0;
        using var zip=new ZipArchive(data,ZipArchiveMode.Read);
        if(count!=expected || original.Entries.Count!=zip.Entries.Count)throw new InvalidDataException("CSV count mismatch.");
        foreach(var entry in original.Entries)
        {
            using var a=entry.Open();
            using var b=zip.GetEntry(entry.FullName)!.Open();
            using var left=new MemoryStream();
            using var right=new MemoryStream();
            a.CopyTo(left);
            b.CopyTo(right);
            if(!left.ToArray().AsSpan().SequenceEqual(right.ToArray()))throw new InvalidDataException("CSV bytes changed.");
        }
        var po=zip.Entries.Single(e=>e.FullName.EndsWith(".po",StringComparison.Ordinal));
        using var poReader=new StreamReader(po.Open(),new UTF8Encoding(false,true));
        var lines=poReader.ReadToEnd().Split('\n');
        int messages=lines.Count(l=>l.StartsWith("msgid ",StringComparison.Ordinal))-1;
        if(messages!=count || lines.Count(l=>l.StartsWith("msgstr ",StringComparison.Ordinal))!=messages+1 ||
            !lines.Contains("\"Language: de\\n\""))throw new InvalidDataException("PO mismatch.");
        bool portable=zip.GetEntry("Godot/Portable/override.cfg")!=null;
        using var replay=new MemoryStream();
        var cold=new Model();
        var next=new CreatorBatch(CreatorFormat.Csv,new(),cold,new(),TextWriter.Null,null);
        int reused=await CreatorCsv.ExportToStreamAsync(input,replay,"en","de",next.Translate,token,next,zip);
        replay.Position=0;
        using var repeated=new ZipArchive(replay,ZipArchiveMode.Read);
        if(cold.Requests!=0 || reused!=count || repeated.Entries.Count!=zip.Entries.Count)
            throw new InvalidDataException("Godot replay mismatch.");
        int identical=0;
        foreach(var entry in zip.Entries.Where(e=>e.FullName!="report.txt"))
        {
            using var a=entry.Open();
            using var b=repeated.GetEntry(entry.FullName)!.Open();
            if(!System.Security.Cryptography.SHA256.HashData(a).SequenceEqual(System.Security.Cryptography.SHA256.HashData(b)))
                throw new InvalidDataException("Replayed Godot file differs.");
            identical++;
        }
        return new{model.Calls,model.Requests,model.Masked,count,messages,portable,reused,identical,replayRequests=cold.Requests};
    }

    private static string[][] Rows(Stream input)
    {
        using var csv=new TextFieldParser(input,new UTF8Encoding(false,true)){TrimWhiteSpace=false};
        csv.SetDelimiters(",");
        var result=new List<string[]>();
        while(!csv.EndOfData)
        {
            if(csv.ReadFields() is { } fields)result.Add(fields);
        }
        return result.ToArray();
    }

    internal static object Verify(string executable,ZipArchive archive,int transformed,CancellationToken token)
    {
        var compiled=new GodotCompiledCatalog();
        var tables=GodotLocalizationPack.Read(executable,token,out _,compiled);
        compiled.Append(tables,"en","de",new());
        int written=0,unchanged=0,nonempty=0,rows=0,bonuses=0;
        var po=GodotCompiledCatalog.PreviousPo(archive,"de",token);
        foreach(var entry in archive.Entries.Where(e=>e.FullName.EndsWith(".csv",StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            var original=Rows(new MemoryStream(tables[entry.FullName],false));
            var result=Rows(entry.Open());
            int source=Array.IndexOf(original[0],"en");
            if(source<1 || result.Length!=original.Length || result[0][^1]!="de")
                throw new InvalidDataException("Unexpected layout or row loss.");
            for(int i=0;i<result.Length;i++)
            {
                var before=original[i];
                var after=result[i];
                bool recovered=entry.FullName==compiled.TableName;
                if(recovered)
                {
                    if(after.Length!=before.Length || !before[..^1].SequenceEqual(after[..^1]) ||
                       (before[^1].Length!=0 && before[^1]!=after[^1]))
                        throw new InvalidDataException("Recovered table changed.");
                }
                else if(after.Length!=before.Length+1 || !before.SequenceEqual(after.Take(before.Length)))
                    throw new InvalidDataException("Key or existing locale changed.");
                if(i==0)continue;
                rows++;
                if(!string.IsNullOrWhiteSpace(before[source]))nonempty++;
                if(CreatorCsv.BonusPrefix(before[source]) is {Length:>0} prefix)
                {
                    if(after[^1].Length!=0 || po.GetValueOrDefault(before[0])!=prefix+"Simulation "+before[source][prefix.Length..].Trim())
                        throw new InvalidDataException("Unsafe or missing bonus.");
                    written++;
                    bonuses++;
                    continue;
                }
                if(after[^1].Length==0 || recovered && before[^1].Length>0){unchanged++;continue;}
                if(after[^1].Trim()!="Simulation "+before[source].Trim())
                    throw new InvalidDataException("Wrong row mapping.");
                written++;
            }
        }
        if(written==0 || written!=transformed)throw new InvalidDataException("Wrong number of writes.");
        using var report=new StreamReader(archive.GetEntry("report.txt")!.Open());
        string text=report.ReadToEnd();
        int filtered=text.Split("empty, non-prose or unsupported format").Length-1;
        return new{rows,nonempty,written,unchanged,filtered,bonuses};
    }
}
