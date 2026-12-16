using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal static partial class CreatorRenPy
{
    // Treat scripts and archives as data. Only candidate display strings enter the provider.
    private const string StringToken = """(?:"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*')""";
    private static readonly Regex ProjectLine = Pattern(
        $@"(?:(?<screen>textbutton|text|label|tooltip) +|(?<actor>{StringToken}|{Id}(?:\.{Id})*)(?: +@? *-?{Id})* +)?" +
        $@"(?<marked>_+\( *)?(?<body>{StringToken})(?<tail>.*)");
    private static readonly Regex PythonBlock = Pattern(@"(?:init(?: +-?\d+)? +)?python(?: +.*)? *: *(?:#.*)?");
    private static readonly Regex SayTail = Pattern($@"(?: +nointeract)?(?: +id +{Id})?(?: +with +{Id})? *(?:#.*)?");
    private static readonly Regex ChoiceTail = Pattern(@"(?: +if +.+)? *: *(?:#.*)?");

    internal static async Task<int> ProjectAsync(string input,string output,string source,string target,
        Func<string,CancellationToken,Task<string>> translate,CancellationToken token,string? fonts)
    {
        var project=new DirectoryInfo(input);
        var game=new DirectoryInfo(Path.Combine(project.FullName,"game"));
        ValidateParents(game);
        if(GameLibrary.Inside(project.FullName,output) || GameLibrary.Inside(project.FullName,GameLibrary.Root))
            throw new IOException("Choose a project outside the translator and a ZIP outside the project.");
        var report=new StringBuilder("TranslatorLAB | Ren'Py source scan\nReview machine drafts. Compiled scripts cover recognized dialogue and choices only. Dynamic text, Python and existing tl folders are excluded.\n");
        var lines=new Dictionary<string,string>(StringComparer.Ordinal);
        long bytes=0;
        int files=0, skipped=0;
        var scanner=new GameTextCatalogScanner();
        var scripts=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
        static bool Allowed(string rel)
        {
            var parts=rel.Replace('\\','/').Split('/');
            return (rel.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase)) &&
                !parts.Any(x=>x.ToLowerInvariant() is "" or "." or ".." or "tl" or "saves" or "cache" or "livetranslatordata" ||
                    x.Any(char.IsControl) || x.Contains(':')) &&
                !parts[^1].StartsWith("zz_live_translator",StringComparison.OrdinalIgnoreCase) &&
                !parts[^1].StartsWith("zz_translatorlab",StringComparison.OrdinalIgnoreCase);
        }
        void Remember(string rel,byte[] data)
        {
            if((bytes+=data.Length)>128L*1024*1024 || scripts.Count>=8192)
                throw new IOException("Ren'Py source exceeds the project scan limit.");
            scripts.TryAdd(rel.Replace('\\','/'),data);
        }
        var paths=GameTextCatalogScanner.EnumerateFiles(game.FullName,token)
            .Where(p=>Path.GetExtension(p).ToLowerInvariant() is ".rpy" or ".rpyc" or ".rpa")
            .Take(8193).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if(paths.Length>8192)throw new InvalidDataException("Too many Ren'Py files.");
        foreach(var path in paths)
        {
            var rel=Path.GetRelativePath(game.FullName,path);
            if(!Allowed(rel))continue;
            if(rel.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase) && File.Exists(path[..^1]))continue;
            if(new FileInfo(path).Length>64*1024*1024)throw new InvalidDataException("Oversized Ren'Py file.");
            Remember(rel,await File.ReadAllBytesAsync(path,token).ConfigureAwait(false));
        }
        foreach(var path in paths.Where(p=>p.EndsWith(".rpa",StringComparison.OrdinalIgnoreCase)))
        {
            var rel=Path.GetRelativePath(game.FullName,path);
            if(!Allowed(Path.ChangeExtension(rel,".rpy")))continue;
            try
            {
                var archive=GameTextCatalogScanner.ReadRenPySourceArchiveFiles(path,Allowed,token,includeCompiled:true);
                foreach(var (name,data) in archive)if(data!=null)Remember(name,data);
            }
            catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException or OverflowException)
            {
                skipped++;
                report.AppendLine($"{rel}: skipped unreadable archive");
            }
        }
        foreach(var (rel,content) in scripts)
        {
            token.ThrowIfCancellationRequested();
            if(rel.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase))
            {
                if(scripts.ContainsKey(rel[..^1]))continue;
                try
                {
                    var items=scanner.CreatorDialogue(content,rel,token);
                    if(items.Count==0)report.AppendLine($"{rel}: no supported compiled dialogue");
                    foreach(var text in items)
                    {
                        if((bytes+=text.Length*2L)>192L*1024*1024 || lines.Count>=250000)
                            throw new IOException("Too much compiled text.");
                        lines.TryAdd(text,rel);
                    }
                    files++;
                }
                catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException or DecoderFallbackException or OverflowException)
                {
                    report.AppendLine($"{rel}: skipped unsupported compiled data");
                    skipped++;
                }
                continue;
            }
            files++;
            using var reader=new StringReader(Utf8.GetString(content).TrimStart('\uFEFF'));
            int block=-1,screen=-1,n=0;
            string? triple=null;
            while(reader.ReadLine() is { } raw)
            {
                token.ThrowIfCancellationRequested();
                n++;
                var line=raw.TrimStart();
                if(line.Length>16384){skipped++;continue;}
                if(triple!=null)
                {
                    if(line.Contains(triple,StringComparison.Ordinal))triple=null;
                    continue;
                }
                if(line.Length==0 || line[0]=='#')continue;
                int indent=raw.Length-line.Length;
                if(block>=0 && indent>block)continue;
                block=-1;
                if(indent<=screen)screen=-1;
                if(line.StartsWith("screen ",StringComparison.Ordinal))
                { screen=indent; continue; }
                if(PythonBlock.IsMatch(line) || line.StartsWith("translate ",StringComparison.Ordinal) ||
                    line.StartsWith("testcase ",StringComparison.Ordinal) || line.StartsWith("testsuite ",StringComparison.Ordinal) ||
                    line.StartsWith("style ",StringComparison.Ordinal))
                { block=indent; continue; }
                if(line.Contains("\"\"\"") || line.Contains("'''"))
                {
                    var q=line.Contains("\"\"\"")?"\"\"\"":"'''";
                    if(line.IndexOf(q,StringComparison.Ordinal)==line.LastIndexOf(q,StringComparison.Ordinal))triple=q;
                    skipped++;
                    continue;
                }
                if(line[0]=='$'){skipped++;continue;}
                var m=ProjectLine.Match(line);
                if(!m.Success)continue;
                // Screen language has properties that resemble character dialogue.
                // Only display statements qualify, and language names stay native.
                if(screen>=0 && !m.Groups["screen"].Success)continue;
                if(m.Groups["screen"].Value=="textbutton" &&
                    Regex.IsMatch(m.Groups["tail"].Value,@"\bLanguage\s*\(",RegexOptions.CultureInvariant))continue;
                var actor=m.Groups["actor"].Value;
                if(Statements.Contains(actor.Split('.')[0]) && actor!="extend")continue;
                var tail=m.Groups["tail"].Value;
                if(m.Groups["marked"].Success)
                {
                    if(!tail.TrimStart().StartsWith(')'))continue;
                    tail=tail.TrimStart()[1..];
                }
                if(!m.Groups["screen"].Success && !SayTail.IsMatch(tail) && !ChoiceTail.IsMatch(tail))
                {skipped++;continue;}
                var literal=m.Groups["body"].Value;
                var text=Unquote(literal[1..^1]);
                if(string.IsNullOrWhiteSpace(text) || text.Length>8192 || !text.Any(char.IsLetter))continue;
                lines.TryAdd(text,$"{rel}:{n}");
                if(lines.Count>250000)throw new InvalidDataException("Too many distinct strings.");
            }
        }
        if(lines.Count==0)throw new InvalidDataException("No supported Ren'Py source in project/game/. Select the project root.");
        report.AppendLine($"Source files: {files} | Unique candidates: {lines.Count} | Skipped statements: {skipped}");
        string scratch=Path.Combine(GameLibrary.Root,"Exports",Guid.NewGuid().ToString("N"));
        GameLibrary.Guard(scratch);
        try
        {
            var data=Directory.CreateDirectory(Path.Combine(scratch,"game")).FullName;
            var store=new RenPyNativeTranslationStore(data,source,target,sourceLayerResolved:true);
            var cache=new TranslationCache(Path.Combine(scratch,"strings.json"),store);
            foreach(var (text,where) in lines)
            {
                token.ThrowIfCancellationRequested();
                var value=await TranslateCheckedAsync(text,translate,token,false).ConfigureAwait(false);
                if(string.IsNullOrWhiteSpace(value) || value==text)
                {
                    report.AppendLine($"{where}: skipped or unchanged");
                    continue;
                }
                if(text.Length<=24)report.AppendLine($"{where}: review | {text.ReplaceLineEndings(" ")} => {value.ReplaceLineEndings(" ")}");
                cache.Set(source,target,"dialogue",text,value);
            }
            var result=await new RenPyNativePackageService(fonts).ExportAsync(cache,target,output,
                cancellationToken:token,creatorReport:report.ToString()).ConfigureAwait(false);
            return result.TranslatedStrings;
        }
        finally { if(Directory.Exists(scratch))Directory.Delete(scratch,true); }
    }

    private static string? Unquote(string literal)
    {
        var result=new StringBuilder();
        for(int i=0;i<literal.Length;i++)
        {
            if(literal[i]!='\\'){result.Append(literal[i]);continue;}
            char c=literal[++i] switch { 'n'=>'\n','t'=>'\t',' '=>' ','\\'=>'\\','"'=>'"','\''=>'\'',_=>'\0' };
            if(c=='\0')return null;
            result.Append(c);
        }
        return result.ToString();
    }
}
