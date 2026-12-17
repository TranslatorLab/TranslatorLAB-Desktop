using System.IO.Compression;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

internal static class CreatorUnity
{
    internal const string Table="BepInEx/config/TranslatorLAB-Mono.json";
    private const int Limit=64*1024*1024;
    private const string Format="TranslatorLAB-Mono-1";

    internal static async Task<int> ExportAsync(string input,string output,string source,string target,
        CreatorBatch batch,CancellationToken token,string? previous)
    {
        var game=GameDetector.Detect(input);
        if(game.Engine!=GameEngineKind.UnityMono)throw new InvalidDataException("Only Windows Unity Mono x64 is supported.");
        var runtime=PackagePaths.ResolveResourceDirectory("unity-loader");
        var rows=new GameTextCatalogScanner().UnityProject(game,token);
        using var prior=previous==null?null:ZipFile.OpenRead(previous);
        using var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        return await Write(game,rows,file,source,target,batch,token,runtime,prior).ConfigureAwait(false);
    }

    internal static async Task<int> Write(GameInfo game,IEnumerable<CatalogEntry> rows,Stream stream,
        string source,string target,CreatorBatch batch,CancellationToken token,string runtime,ZipArchive? previous=null)
    {
        token.ThrowIfCancellationRequested();
        if(game.Engine!=GameEngineKind.UnityMono || source==target || HyLanguageCatalog.Find(source)==null ||
            HyLanguageCatalog.Find(target)==null)throw new InvalidDataException("Unity Mono x64 and two languages required.");
        string dataName=Path.GetFileName(game.DataDirectory);
        string prefix=source+"\u001e"+target+"\u001edialogue\u001e";
        var prior=new Dictionary<string,string>(StringComparer.Ordinal);
        if(previous!=null)
        {
            var files=previous.Entries.Where(e=>e.FullName==Table).Take(2).ToArray();
            if(files.Length!=1 || files[0].Length is <=0 or >Limit)throw new InvalidDataException("Missing Unity Mono table.");
            using var input=files[0].Open();
            var bytes=new byte[(int)files[0].Length];
            await input.ReadExactlyAsync(bytes,token).ConfigureAwait(false);
            if(input.ReadByte()!=-1)throw new InvalidDataException();
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=3});
            var root=doc.RootElement;
            if(root.GetProperty("format").GetString()!=Format || root.GetProperty("source").GetString()!=source ||
               root.GetProperty("target").GetString()!=target || root.GetProperty("dataName").GetString()!=dataName)
                throw new InvalidDataException("Different Unity project or languages.");
            foreach(var item in root.GetProperty("entries").EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if(prior.Count>=200000 || !item.Name.StartsWith(prefix,StringComparison.Ordinal) ||
                   !prior.TryAdd(item.Name,item.Value.GetString()??""))throw new InvalidDataException("Invalid Unity entry.");
            }
        }
        // Never copy a project DLL, an old ZIP executable or a third-party plugin.
        bool clean=!new[]{"BepInEx","MelonLoader","winhttp.dll","version.dll","doorstop_config.ini","dobby.dll","doorstop_libs"}
            .Any(n=>Path.Exists(Path.Combine(game.RootDirectory,n)));
        var filesToCopy=UnityLoaderInstaller.ExportFiles(clean).ToArray();
        foreach(var name in filesToCopy)
        {
            var info=new FileInfo(Path.Combine(runtime,name));
            if(!info.Exists || info.Length is <=0 or >16777216 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Missing Unity runtime component: "+name);
        }
        var entries=new Dictionary<string,string>(StringComparer.Ordinal);
        int skipped=0,reused=0;
        var texts=rows.Select(r=>r.Text.Replace("\r\n","\n").Replace('\r','\n').Trim()).Distinct(StringComparer.Ordinal);
        foreach(var group in texts.Chunk(512))
        {
            var pending=new Dictionary<string,ProtectedText>(StringComparer.Ordinal);
            foreach(string text in group)
            {
                token.ThrowIfCancellationRequested();
                if(!GameTextCatalogScanner.IsPlayerVisibleCandidate(text) || CreatorCsv.Prepare(text) is not {} draft)
                {skipped++;continue;}
                if(prior.TryGetValue(prefix+text,out var saved) && CreatorCsv.ValidTranslation(text,saved))
                {
                    entries.Add(prefix+text,saved);
                    reused++;
                    batch.ReportReuse();
                }
                else pending.Add(text,draft);
            }
            await batch.PrepareAsync(pending.Values.Select(p=>p.Text),token).ConfigureAwait(false);
            foreach(var (text,draft) in pending)
            {
                var reply=await batch.Translate(draft.Text,token).ConfigureAwait(false);
                var value=RenPyTextProtector.Restore(reply,draft);
                if(value==null || !CreatorCsv.ValidTranslation(text,value)){skipped++;continue;}
                entries.Add(prefix+text,value.Trim());
            }
            if(entries.Count>200000)throw new InvalidDataException("Unity language table too large.");
        }
        if(entries.Count==0)throw new InvalidDataException("No usable Unity Mono translations.");
        var table=JsonSerializer.SerializeToUtf8Bytes(new{format=Format,dataName,source,target,entries});
        if(table.Length>Limit)throw new InvalidDataException("Unity language table exceeds 64 MiB.");
        using var zip=new ZipArchive(stream,ZipArchiveMode.Create,true);
        using(var output=zip.CreateEntry(Table).Open())output.Write(table);
        foreach(string name in filesToCopy)
        {
            using var input=File.OpenRead(Path.Combine(runtime,name));
            using var output=zip.CreateEntry(name).Open();
            await input.CopyToAsync(output,token).ConfigureAwait(false);
        }
        using(var license=typeof(CreatorUnity).Assembly.GetManifestResourceStream("NativeLanguage.GPL-3.0.txt")!)
        using(var copy=zip.CreateEntry("TranslatorLAB-GPL-3.0.txt").Open())
            await license.CopyToAsync(copy,token).ConfigureAwait(false);
        using var report=new StreamWriter(zip.CreateEntry("TranslatorLAB-report.txt").Open());
        report.WriteLine($"TranslatorLAB Unity Mono x64 | {source} -> {target} | {entries.Count} entries | reused {reused} | skipped {skipped}");
        report.WriteLine("TranslatorLAB Unity plugin: GPL-3.0-only. Include the corresponding plugin source when redistributing.");
        report.WriteLine(clean?"For a clean Windows x64 Mono test copy only. Includes BepInEx 5. Never overwrite another loader.":
            "Plugin only. Requires a compatible BepInEx 5 installation. Back up any previous TranslatorLAB plugin and table first.");
        report.WriteLine("Merge beside the original EXE in a separate copy. No model or controller required. Check fonts and game behavior before distribution.");
        return entries.Count;
    }
}
