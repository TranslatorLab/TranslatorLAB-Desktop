using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TranslatorLab.App;

// Import only our data table. No entry is ever extracted, executed or copied to the output.
internal sealed class CreatorReview
{
    internal sealed class Row(string original,string draft,string location)
    {
        public string Original { get; }=original;
        public string Draft { get; }=draft;
        public string Location { get; }=location;
        public string Value { get; set; }=draft;
        public bool Changed=>Value!=Draft;
        internal bool AutomaticMenu {get;init;}
        public bool Valid=>Safe(Original,Value);
        public override string ToString()=>Original.ReplaceLineEndings(" ");
    }
    private static readonly UTF8Encoding Utf8=new(false,true);
    public string Source { get; }
    public string Target { get; }
    public IReadOnlyList<Row> Rows { get; }
    internal CreatorReview(string source,string target,List<Row> rows)=>(Source,Target,Rows)=(source,target,rows);
    private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text)));
    private static string MenuHash(string text,string value)=>Hash(text+"\0"+value);
    internal static void AppendMenu(StringBuilder report,string text,string value) =>
        report.Append("AUTO-MENU ").AppendLine(MenuHash(text,value));

    internal static void AppendLocation(StringBuilder report,string text,string location)
    {
        if(string.IsNullOrEmpty(location) || report.Length>=12*1024*1024)return;
        report.Append("LOC ").Append(Hash(text)).Append(' ').AppendLine(location[..Math.Min(location.Length,512)].ReplaceLineEndings(" "));
    }

    internal static bool Safe(string source,string value)
    {
        if(source.Length is 0 or >8192 || string.IsNullOrWhiteSpace(source) ||
            source.Any(c=>char.IsControl(c) && c is not ('\n' or '\t')))return false;
        if(string.IsNullOrWhiteSpace(value) || value.Length>32768 ||
            value.Any(c=>char.IsControl(c) && c is not ('\n' or '\t') || c is '\u2028' or '\u2029' or '\uFEFF'))return false;
        var a=RenPyTextProtector.Protect(source,renPySyntax:true);
        var b=RenPyTextProtector.Protect(value,renPySyntax:true);
        return !b.Text.Contains('[') && !b.Text.Contains('{') &&
            RenPyTextProtector.HasSameRenPyControls(source,value) && a.Tokens.Values.SequenceEqual(b.Tokens.Values);
    }

    private static string Content(ZipArchiveEntry entry,int limit)
    {
        if(entry.Length<1 || entry.Length>limit)throw new InvalidDataException("Review entry size exceeds limit.");
        var bytes=new byte[(int)entry.Length];
        using var stream=entry.Open();
        stream.ReadExactly(bytes);
        if(stream.ReadByte()!=-1)throw new InvalidDataException("Invalid ZIP size.");
        return Utf8.GetString(bytes).TrimStart('\uFEFF');
    }

    internal static CreatorReview Load(string path,CancellationToken token)=>LoadFile(path,token,null);

    internal static CreatorReview LoadPrevious(string path,CancellationToken token,Action<int> skippedLegacyLine)
        =>LoadFile(path,token,skippedLegacyLine);

    private static CreatorReview LoadFile(string path,CancellationToken token,Action<int>? skippedLegacyLine)
    {
        token.ThrowIfCancellationRequested();
        var file=new FileInfo(path);
        if(file.Length>256*1024*1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException();
        using var stream=File.OpenRead(path);
        return ReadArchive(stream,token,skippedLegacyLine);
    }

    internal static CreatorReview Load(Stream stream,CancellationToken token)=>ReadArchive(stream,token,null);

    private static CreatorReview ReadArchive(Stream stream,CancellationToken token,Action<int>? skippedLegacyLine)
    {
        token.ThrowIfCancellationRequested();
        using var archive=new ZipArchive(stream,ZipArchiveMode.Read,leaveOpen:true);
        if(archive.Entries.Count>64)throw new InvalidDataException();
        var tables=archive.Entries.Where(e=>e.FullName.EndsWith("/live_translator/strings.rpy",StringComparison.Ordinal)).ToArray();
        // Standalone cache exports also include the switch. Do not rebuild
        // a source-layer package from strings alone and lose its dialogue.
        if(tables.Length!=1 || archive.GetEntry("game/zz_translatorlab_switch.rpy")==null ||
            archive.Entries.Any(e=>e.FullName.EndsWith("/zz_live_translator_source_fallback.rpy",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Expected a TranslatorLAB standalone Ren’Py project ZIP (1.4.88+).");
        using var input=new StringReader(Content(tables[0],64*1024*1024));
        if(input.ReadLine() is not ("# TranslatorLAB standalone native strings v1" or "# EN-CN Live Translator standalone native strings v1"))throw new InvalidDataException();
        var pair=input.ReadLine()??"";
        const string prefix="# Language pair: ";
        if(!pair.StartsWith(prefix,StringComparison.Ordinal))throw new InvalidDataException();
        var codes=pair[prefix.Length..].Split(" -> ");
        if(codes.Length!=2 || codes.Any(c=>HyLanguageCatalog.Find(c)?.Code!=c) || codes[0]==codes[1])
            throw new InvalidDataException("Unknown language pair.");
        var lang="live_translator_"+RenPyNativeTranslationStore.StandardLanguageName(codes[1])+
            (codes[0]=="en"?"":"_from_"+codes[0].Replace('-','_').ToLowerInvariant());
        if(tables[0].FullName!=$"game/tl/{lang}/live_translator/strings.rpy" ||
            input.ReadLine()!="" || input.ReadLine()!=$"translate {lang} strings:")throw new InvalidDataException();
        var locations=new Dictionary<string,string>();
        var automaticMenus=new HashSet<string>(StringComparer.Ordinal);
        if(archive.GetEntry("TranslatorLAB-report.txt") is {Length:>0 and <=16777216} report)
        {
            using var metadata=new StringReader(Content(report,16777216));
            while(metadata.ReadLine() is {} line)
            {
                token.ThrowIfCancellationRequested();
                if(line.Length==74 && line.StartsWith("AUTO-MENU ",StringComparison.Ordinal))
                    automaticMenus.Add(line[10..]);
                if(line.Length is >69 and <600 && line.StartsWith("LOC ",StringComparison.Ordinal) && line[68]==' ')
                    locations.TryAdd(line[4..68],line[69..]);
            }
        }
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var rows=new List<Row>();
        int n=4;
        while(input.ReadLine() is {} old)
        {
            token.ThrowIfCancellationRequested();
            n++;
            if(string.IsNullOrWhiteSpace(old))continue;
            if(!old.StartsWith("    old ",StringComparison.Ordinal) || input.ReadLine() is not {} next ||
                !next.StartsWith("    new ",StringComparison.Ordinal))throw new InvalidDataException("Unexpected statement in strings.rpy.");
            var source=RenPyNativeTranslationStore.ReadString(old[8..],n);
            var value=RenPyNativeTranslationStore.ReadString(next[8..],++n);
            if(seen.Count>=250000 || !seen.Add(source) || source.Length is 0 or >8192)
                throw new InvalidDataException($"Invalid translation at line {n}.");
            if(!Safe(source,value))
            {
                // Earlier exports treated {} as a protected format token.
                // Discard only that legacy case on incremental import. The
                // replacement is a validation probe and is never persisted.
                if(skippedLegacyLine!=null && value.Length<=32768 &&
                    source.Contains("{}",StringComparison.Ordinal) && !RenPyTextProtector.HasSameRenPyControls(source,source)
                    && Safe(source.Replace("{}","{legacy_empty}"),value.Replace("{}","{legacy_empty}")))
                {
                    skippedLegacyLine(n);
                    continue;
                }
                throw new InvalidDataException($"Invalid translation at line {n}.");
            }
            rows.Add(new(source,value,locations.GetValueOrDefault(Hash(source),"")){
                AutomaticMenu=automaticMenus.Count>0 && automaticMenus.Contains(MenuHash(source,value))
            });
        }
        if(seen.Count==0)throw new InvalidDataException("No strings to review.");
        return new(codes[0],codes[1],rows);
    }

    internal async Task SaveAsync(string destination,CancellationToken token,string? fonts=null)
    {
        destination=Path.GetFullPath(destination);
        if(File.Exists(destination) || !destination.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new ZIP name.");
        var scratch=Path.Combine(GameLibrary.Root,"Exports",Guid.NewGuid().ToString("N"));
        GameLibrary.Guard(scratch);
        var temp=Path.Combine(Path.GetDirectoryName(destination)!,Guid.NewGuid().ToString("N")+".zip");
        try
        {
            var store=new RenPyNativeTranslationStore(Directory.CreateDirectory(Path.Combine(scratch,"game")).FullName,
                Source,Target,sourceLayerResolved:true);
            var table=new Dictionary<string,string>(StringComparer.Ordinal);
            var report=new StringBuilder($"TranslatorLAB | Offline review | {Source} -> {Target} | {Rows.Count} strings | {Rows.Count(r=>r.Changed)} edits\n");
            foreach(var row in Rows)
            {
                token.ThrowIfCancellationRequested();
                if(!row.Valid || !table.TryAdd(row.Original,row.Value))throw new InvalidDataException("Invalid translation.");
                if(row.AutomaticMenu && !row.Changed)AppendMenu(report,row.Original,row.Value);
                AppendLocation(report,row.Original,row.Location);
            }
            await new RenPyNativePackageService(fonts).ExportCreatorAsync(store,table,temp,report.ToString(),token).ConfigureAwait(false);
            var check=Load(temp,token).Rows.ToDictionary(r=>r.Original,r=>r.Value,StringComparer.Ordinal);
            if(check.Count!=Rows.Count || Rows.Any(row=>check.GetValueOrDefault(row.Original)!=row.Value))
                throw new InvalidDataException("The rebuilt package did not preserve all translations.");
            token.ThrowIfCancellationRequested();
            File.Move(temp,destination);
        }
        finally
        {
            File.Delete(temp);
            if(Directory.Exists(scratch))Directory.Delete(scratch,true);
        }
    }
}
