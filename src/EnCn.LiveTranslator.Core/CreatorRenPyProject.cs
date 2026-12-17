using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal static partial class CreatorRenPy
{
    internal static async Task<int> ProjectAsync(string input,string output,string source,string target,
        CreatorBatch batch,CancellationToken token,string? fonts,string? previousPack,bool dialogue=false)
    {
        var project=new DirectoryInfo(dialogue?Path.GetDirectoryName(Path.GetFullPath(input))!:input);
        ValidateParents(dialogue?project:new DirectoryInfo(Path.Combine(project.FullName,"game")));
        if(GameLibrary.Inside(project.FullName,output) || GameLibrary.Inside(project.FullName,GameLibrary.Root))
            throw new IOException("Choose a project outside the translator and a ZIP outside the project.");
        var scan=await (dialogue?ScanDialogueAsync(input,token):ScanProjectAsync(input,token)).ConfigureAwait(false);
        var (lines,locations,report,_)=scan;
        var fixedButtons=scan.ResolveButtons(source,target);
        if(lines.Count==0)throw new InvalidDataException("No supported Ren'Py source in project/game/. Select the project root or import an SDK dialogue.tab.");
        string scratch=Path.Combine(GameLibrary.Root,"Exports",Guid.NewGuid().ToString("N"));
        GameLibrary.Guard(scratch);
        try
        {
            var data=Directory.CreateDirectory(Path.Combine(scratch,"game")).FullName;
            var store=new RenPyNativeTranslationStore(data,source,target,sourceLayerResolved:true);
            var table=new Dictionary<string,string>(StringComparer.Ordinal);
            int unchanged=0,rejected=0,reused=0,menuCount=0;
            var previous=new Dictionary<string,string>(StringComparer.Ordinal);
            if(previousPack!=null)
            {
                var review=CreatorReview.LoadPrevious(previousPack,token,
                    line=>report.AppendLine($"Previous table line {line}: empty tag or runtime placeholder, not reused"));
                if(review.Source!=source || review.Target!=target)
                    throw new InvalidDataException("The previous ZIP must use the same source and target languages.");
                foreach(var row in review.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    if(!row.AutomaticMenu && row.Original!=row.Value)previous.Add(row.Original,row.Value);
                }
            }
            IEnumerable<string> Pending()
            {
                foreach(var text in lines.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    if(!previous.ContainsKey(text) && !fixedButtons.ContainsKey(text) && PrepareForTranslation(text) is {} entry)
                        yield return batch.ProjectInput(entry);
                }
            }
            await batch.PrepareAsync(Pending(),token).ConfigureAwait(false);
            foreach(var (text,where) in lines)
            {
                token.ThrowIfCancellationRequested();
                if(!RenPyTextProtector.HasSameRenPyControls(text,text))
                {
                    rejected++;
                    report.AppendLine($"{where}: check source text tags or runtime placeholders, original retained");
                    continue;
                }
                string? value;
                if(previous.TryGetValue(text,out var approved))
                {
                    value=approved;
                    reused++;
                }
                else if(fixedButtons.TryGetValue(text,out var button))
                {
                    value=button;
                    menuCount++;
                }
                else value=await batch.TranslateProjectAsync(text,token).ConfigureAwait(false);
                if(value==text)
                {
                    unchanged++;
                    report.AppendLine($"{where}: unchanged, original retained");
                    continue;
                }
                if(string.IsNullOrWhiteSpace(value) || !CreatorReview.Safe(text,value))
                {
                    rejected++;
                    report.AppendLine($"{where}: unsupported syntax or unsafe translation, original retained");
                    continue;
                }
                if(text.Length<=24)report.AppendLine($"{where}: review | {text.ReplaceLineEndings(" ")} => {value.ReplaceLineEndings(" ")}");
                var location=string.Join(" | ",locations[text]);
                if(!previous.ContainsKey(text) && fixedButtons.ContainsKey(text))
                    CreatorReview.AppendMenu(report,text,value);
                CreatorReview.AppendLocation(report,text,location);
                table.Add(text,value);
            }
            report.AppendLine($"System buttons from reviewed menu dictionary: {menuCount}");
            report.AppendLine($"Reused from previous ZIP: {reused} | Written: {table.Count} | Original retained: {unchanged} | Needs review: {rejected}");
            var result=await new RenPyNativePackageService(fonts).ExportCreatorAsync(store,table,output,report.ToString(),token).ConfigureAwait(false);
            return result.TranslatedStrings;
        }
        finally { if(Directory.Exists(scratch))Directory.Delete(scratch,true); }
    }

    internal sealed record ProjectScan(Dictionary<string,string> Lines,Dictionary<string,List<string>> Locations,
        StringBuilder Report,HashSet<string> SystemButtons)
    {
        internal Dictionary<string,string> ResolveButtons(string source,string target)
        {
            var result=new Dictionary<string,string>(StringComparer.Ordinal);
            if (!CommonGameUiTranslations.English(source) || SystemButtons.Count==0) return result;
            var labels=CommonGameUiTranslations.Labels(target);
            foreach(var text in SystemButtons)
            {
                if(!CommonGameUiTranslations.TryResolve(text,out var key,out _,out var prefix,out var suffix)
                    || !labels.TryGetValue(key,out var translated)) continue;
                string value=text[..(text.Length-text.TrimStart().Length)]+prefix+translated+suffix+text[text.TrimEnd().Length..];
                if(CreatorReview.Safe(text,value)) result.Add(text,value);
            }
            return result;
        }
    }

    internal static async Task<ProjectScan> ScanProjectAsync(string input,CancellationToken token)
    {
        var game=new DirectoryInfo(Path.Combine(Path.GetFullPath(input),"game"));
        ValidateParents(game);
        var report=new StringBuilder("TranslatorLAB | Ren'Py source scan\nReview machine drafts. Compiled scripts cover recognized dialogue, choices and literal screen labels only. Explicitly marked static display fields and literal notification, input and confirmation prompts are included. Dynamic expressions, other unmarked Python and existing tl folders are excluded.\n");
        var lines=new Dictionary<string,string>(StringComparer.Ordinal);
        var locations=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var systemButtons=new HashSet<string>(StringComparer.Ordinal);
        void Record(string text,string where,bool systemButton=false)
        {
            if(string.IsNullOrWhiteSpace(text))return;
            if(!locations.TryGetValue(text,out var list))
            {
                lines.Add(text,where);
                locations.Add(text,list=[]);
                if(systemButton)systemButtons.Add(text);
            }
            // The native strings table is global. One non-button occurrence,
            // including an unclassified compiled occurrence, vetoes a fixed label.
            if(!systemButton)systemButtons.Remove(text);
            if(lines.Count>250000)throw new InvalidDataException("Too many distinct strings.");
            if(list.Count<5 && !list.Contains(where))list.Add(where);
        }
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
                        Record(text,rel);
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
            skipped+=RenPySourceReader.Scan(reader.ReadLine,rel,token,
                (text,_,_,n)=>Record(text,$"{rel}:{n}"),
                (text,n)=>Record(text,$"{rel}:{n}",true));
        }
        report.AppendLine($"Source files: {files} | Unique candidates: {lines.Count} | Skipped statements: {skipped}");
        return new(lines,locations,report,systemButtons);
    }

    // Normal (non-raw) Ren'Py literals collapse spaces BEFORE decoding escapes.
    internal static string? Unquote(string literal)
    {
        if(literal.Contains("  ",StringComparison.Ordinal))literal=Regex.Replace(literal," {2,}"," ");
        var result=new StringBuilder();
        for(int i=0;i<literal.Length;i++)
        {
            if(literal[i]!='\\'){result.Append(literal[i]);continue;}
            if(++i>=literal.Length)return null;
            switch(literal[i])
            {
                case '[': result.Append("[[");break;
                case '{': result.Append("{{");break;
                case '%': result.Append("%%");break;
                case 'n': result.Append('\n');break;
                case 'u':
                    int start=i+1;
                    while(i+1<literal.Length && i+1<start+4 && char.IsAsciiHexDigit(literal[i+1]))i++;
                    if(i<start)return null;
                    var ch=(char)int.Parse(literal.AsSpan(start,i-start+1),System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture);
                    if(char.IsSurrogate(ch) || char.IsControl(ch) && ch is not ('\n' or '\t'))return null;
                    result.Append(ch);
                    break;
                default:result.Append(literal[i]);break;
            }
        }
        return result.ToString();
    }
}
