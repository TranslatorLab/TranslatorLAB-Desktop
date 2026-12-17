using System.IO.Compression;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

internal static class CreatorCaptions
{
    internal const string Viewer="TranslatorLab.Captions.exe";
    internal static async Task<int> ExportAsync(string input,string output,string source,string target,
        CreatorBatch batch,CancellationToken token,string? previous)
    {
        var game=CaptionRoute.Find(input)?.Source??throw new InvalidDataException("Choose the original Unity IL2CPP, MPQ or TKPK executable.");
        var viewer=PackagePaths.ResolveResourceDirectory("caption-viewer");
        using var old=previous==null?null:ZipFile.OpenRead(previous);
        using var result=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        return await Write(game,result,source,target,batch,token,viewer,old).ConfigureAwait(false);
    }

    internal static async Task<int> Write(ICaptionSource game,Stream output,string source,string target,
        CreatorBatch batch,CancellationToken token,string viewer,ZipArchive? previous=null)
    {
        token.ThrowIfCancellationRequested();
        string project=Path.GetFileNameWithoutExtension(game.Executable);
        RequireViewer(viewer);
        var old=await ReadPrevious(previous,project,source,target,token).ConfigureAwait(false);
        var lines=game.VisibleLines(token);
        var entries=new Dictionary<string,string>(StringComparer.Ordinal);
        int reused=0;
        foreach(var group in lines.Chunk(512))
        {
            var pending=new List<string>();
            foreach(var text in group)
            {
                token.ThrowIfCancellationRequested();
                if(!RenPySourceLanguageLayer.IsCompatibleSourceText(text,source))continue;
                if(old!=null && old.Exact(text,out var value) &&
                    (LocationCodes.Create(text,source)?.PreservedIn(value!)??true))
                {
                    entries.Add(text,value!);
                    reused++;
                    batch.ReportReuse();
                }
                else pending.Add(text);
            }
            await batch.PrepareAsync(pending,token).ConfigureAwait(false);
            foreach(var text in pending)
            {
                var translated=(await batch.Translate(text,token).ConfigureAwait(false)).Trim();
                if(translated==text || translated.Length is 0 or >2048 || translated.Any(char.IsControl))continue;
                entries.Add(text,translated);
            }
        }
        return await WriteTable(output,source,target,project,entries,reused,viewer,token).ConfigureAwait(false);
    }

    internal static async Task<CaptionLookup?> ReadPrevious(ZipArchive? previous,string project,
        string source,string target,CancellationToken token)
    {
        CaptionLookup? old=null;
        if(previous!=null)
        {
            var items=previous.Entries.Where(e=>e.FullName==CaptionLookup.FileName).Take(2).ToArray();
            if(items.Length!=1 || items[0].Length is <=0 or >67108864)throw new InvalidDataException("Invalid previous caption table.");
            using var input=items[0].Open();
            var bytes=new byte[(int)items[0].Length];
            await input.ReadExactlyAsync(bytes,token).ConfigureAwait(false);
            if(input.ReadByte()!=-1)throw new InvalidDataException();
            old=new CaptionLookup(new MemoryStream(bytes));

        }
        if(old!=null && (old.Project!=project || old.Source!=source || old.Target!=target))
            throw new InvalidDataException("Different caption project or language pair.");
        return old;
    }

    private static FileInfo RequireViewer(string viewer)
    {
        var file=new FileInfo(Path.Combine(viewer,Viewer));
        if(!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <=0 or >128*1024*1024)
            throw new InvalidDataException("Missing caption viewer.");
        return file;
    }

    internal static async Task<int> WriteTable(Stream output,string source,string target,string project,
        Dictionary<string,string> entries,int reused,string viewer,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file=RequireViewer(viewer);
        if(entries.Count==0)throw new InvalidDataException("No translatable static captions found.");
        var table=JsonSerializer.SerializeToUtf8Bytes(new{format="TranslatorLAB-Captions-1",source,target,project,entries});
        if(table.Length>67108864)throw new InvalidDataException("Caption table too large.");
        using var zip=new ZipArchive(output,ZipArchiveMode.Create,true);
        using(var stream=zip.CreateEntry(CaptionLookup.FileName).Open())stream.Write(table);
        using(var program=file.OpenRead())
        using(var dest=zip.CreateEntry(Viewer,CompressionLevel.NoCompression).Open())
            await program.CopyToAsync(dest,token).ConfigureAwait(false);
        using(var license=typeof(CreatorCaptions).Assembly.GetManifestResourceStream("NativeLanguage.GPL-3.0.txt")!)
        using(var copy=zip.CreateEntry("TranslatorLAB-GPL-3.0.txt").Open())
            await license.CopyToAsync(copy,token).ConfigureAwait(false);
        using var report=new StreamWriter(zip.CreateEntry("report.txt").Open());
        report.WriteLine($"TranslatorLAB · {source} → {target} · {entries.Count} captions · {reused} reused");
        report.WriteLine("解压至独立目录，打开 TranslatorLab.Captions.exe，选择原文识别语言、区域和游戏窗口。无需安装到游戏。识别不到时保留原文。");
        report.WriteLine("Extract to a separate folder. Run TranslatorLab.Captions.exe. Select the source OCR language, region and game window. Windows x64 with OCR required. Unmatched text stays untranslated.");
        report.WriteLine("GPL-3.0-only viewer. Provide corresponding source when redistributing.");
        return entries.Count;
    }
}
