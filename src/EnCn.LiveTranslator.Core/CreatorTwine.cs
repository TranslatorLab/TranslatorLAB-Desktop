using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// Static Twine 2 input only. The original story remains byte-for-byte intact.
// No page, expression, script or model-provided markup is evaluated by the exporter.
internal static partial class CreatorTwine
{
    private const int MaxInput=64*1024*1024;
    internal const string Marker="<script type=\"application/json\" id=\"translatorlab-sugarcube-v1\">";
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static Regex Pattern(string pattern)=>new(pattern,RegexOptions.IgnoreCase|
        RegexOptions.CultureInvariant|RegexOptions.Singleline,TimeSpan.FromSeconds(3));
    private static readonly Regex Story=Pattern(@"<tw-storydata\b(?<attrs>[^>]*)>");
    private static readonly Regex Passage=Pattern(@"<tw-passagedata\b(?<attrs>[^>]*)>(?<body>[^<]*)</tw-passagedata\s*>");
    private static readonly Regex Attribute=Pattern("""(?:^|\s)([\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)')""");
    private static readonly Regex Spaces=Pattern(@"\s+");
    private static readonly Regex Forbidden=Pattern(@"[$_@<>{}\[\]\\|=~]|://|(?:\b(?:javascript|data):)|(?:\.(?:png|jpg|gif|mp3|webm|ogg|svg|html?)\b)");
    // A common author-defined dialogue convention is (speaker, visible line, mood).
    // Require literal arguments. Never treat an arbitrary macro argument as prose.
    private static readonly Regex Dialogue=Pattern("""\A[a-z]{0,4}dialogue\s+"[^"\\\r\n]{0,100}"\s+"((?:[^"\\]|\\["\\]){1,4000})"(?:\s|$)""");
    private static readonly Regex Caption=Pattern("""\A(?:link|button|linkappend|linkprepend|linkreplace|choice)\s+(?:"([^"\\]+)"|'([^'\\]+)')(?:\s|$)""");
    private static readonly Regex Markup=Pattern(@"''|//|--|~~|\^\^|==|@@|__");
    private static readonly HashSet<string> Special=new(StringComparer.OrdinalIgnoreCase)
    {
        "StoryInit","StoryInterface","Story JavaScript","Story Stylesheet","StoryData","StoryTitle",
        "PassageReady","PassageDone","StoryReady","StoryIncludes","StoryShare"
    };
    private static string Attr(string attrs,string key)
    {
        foreach(Match m in Attribute.Matches(attrs))
            if(m.Groups[1].Value.Equals(key,StringComparison.OrdinalIgnoreCase))
                return WebUtility.HtmlDecode(m.Groups[2].Success?m.Groups[2].Value:m.Groups[3].Value);
        return "";
    }

    internal sealed record Catalog(HashSet<string> Lines,int Passages,int Skipped,int Insert);
    internal static Catalog Scan(string html,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var story=Story.Match(html);
        int end=html.IndexOf("</tw-storydata>",StringComparison.OrdinalIgnoreCase);
        int insert=html.LastIndexOf("</body>",StringComparison.OrdinalIgnoreCase);
        if(!story.Success || end<story.Index+story.Length || insert<end || story.NextMatch().Success ||
           !Attr(story.Groups["attrs"].Value,"format").Equals("SugarCube",StringComparison.OrdinalIgnoreCase) ||
           !Attr(story.Groups["attrs"].Value,"format-version").StartsWith("2.",StringComparison.Ordinal) ||
           html.Contains(Marker,StringComparison.Ordinal) || html.Contains("Content-Security-Policy",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select an original Twine 2 SugarCube 2 HTML export without a restrictive content policy.");
        var lines=new HashSet<string>(StringComparer.Ordinal);
        int passages=0,skipped=0,chars=0;
        foreach(Match m in Passage.Matches(html,story.Index+story.Length))
        {
            token.ThrowIfCancellationRequested();
            if(m.Index+m.Length>end)break;
            if(++passages>50000)throw new InvalidDataException("Too many passages.");
            var attrs=m.Groups["attrs"].Value;
            var name=Attr(attrs,"name");
            var tags=Attr(attrs,"tags").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(name.Length==0 || Special.Contains(name) || tags.Any(t=>t.ToLowerInvariant() is "script" or "stylesheet" or "widget" or "init" or "twine.private" or "twine.system" or "debug"))
            { skipped++;continue; }
            string body=WebUtility.HtmlDecode(m.Groups["body"].Value);
            if(body.Length>1024*1024){skipped++;continue;}
            var candidates=new List<string>();
            if(!ReadBody(body,candidates,token)){skipped++;continue;}
            foreach(string s in candidates)
            {
                if(lines.Add(s))chars+=s.Length;
                if(lines.Count>200000 || chars>16000000)throw new InvalidDataException("Story exceeds translation limits.");
            }
        }
        if(lines.Count==0)throw new InvalidDataException("No supported visible passage text.");
        return new(lines,passages,skipped,insert);
    }

    private static bool ReadBody(string s,List<string> found,CancellationToken token,bool nested=false)
    {
        void Add(string raw)
        {
            if(raw.Length is 0 or >2500)return;
            string text=Spaces.Replace(WebUtility.HtmlDecode(raw)," ").Trim();
            if(text.Length==0 || !text.Any(char.IsLetter) || Forbidden.IsMatch(text) ||
               text.Any(char.IsControl) || text.StartsWith("::",StringComparison.Ordinal))return;
            found.Add(text);
        }
        int i=0;
        bool At(string prefix)=>s.AsSpan(i).StartsWith(prefix,StringComparison.OrdinalIgnoreCase);
        bool SkipTo(string end)
        {
            int pos=s.IndexOf(end,i,StringComparison.OrdinalIgnoreCase);
            if(pos<0)return false;
            i=pos+end.Length;
            return true;
        }
        // Quotes in macro arguments and tag attributes can contain > and >>.
        int Close(int from,string delimiter)
        {
            char quote='\0';
            for(int j=from;j<s.Length;j++)
            {
                if(quote!='\0')
                {
                    if(s[j]=='\\')j++;
                    else if(s[j]==quote)quote='\0';
                }
                else if(s[j] is '\'' or '"' or '\u0060')quote=s[j];
                else if(s.AsSpan(j).StartsWith(delimiter,StringComparison.Ordinal))return j;
            }
            return -1;
        }
        while(i<s.Length)
        {
            token.ThrowIfCancellationRequested();
            if(At("<!--")){if(!SkipTo("-->"))return false;continue;}
            if(At("/*")){if(!SkipTo("*/"))return false;continue;}
            if(At("/%")){if(!SkipTo("%/"))return false;continue;}
            if(At("{{{")){if(!SkipTo("}}}"))return false;continue;}
            if(At("\"\"\"")){i+=3;if(!SkipTo("\"\"\""))return false;continue;}
            if(At("<<") || At("<"))
            {
                bool macro=At("<<");
                int start=i+(macro?2:1);
                int end=Close(start,macro?">>":">");
                if(end<0)return false;
                string content=s[start..end].Trim();
                i=end+(macro?2:1);
                string kind=content.Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant()??"";
                if(macro)
                {
                    if(kind is "script" or "silently" or "widget" or "stylesheet" or "done")
                    {
                        if(!SkipTo("<</"+kind+">>"))return false;
                    }
                    else if(!nested && Dialogue.Match(content) is {Success:true} dialogue)
                    {
                        string visible=dialogue.Groups[1].Value.Replace("\\\"","\"").Replace("\\\\","\\");
                        if(!visible.Contains("<<",StringComparison.Ordinal) && !visible.Contains('='))
                        {
                            var parts=new List<string>();
                            if(ReadBody(visible,parts,token,true))found.AddRange(parts);
                        }
                    }
                    else if(Caption.Match(content) is {Success:true} caption)
                        Add(caption.Groups[1].Success?caption.Groups[1].Value:caption.Groups[2].Value);
                }
                else if(kind is "script" or "style" or "textarea" or "code" or "pre" or "html" or "nowiki" or "template")
                {
                    if(!SkipTo("</"+kind+">"))return false;
                }
                continue;
            }
            if(At("[[") || At("[img[") || At("[<img[") || At("[>img["))
            {
                int end=s.IndexOf("]]",i+2,StringComparison.Ordinal);
                if(end<0)return false;
                if(At("[["))
                {
                    string link=s[(i+2)..end].Split("][",2)[0];
                    int pipe=link.IndexOf('|'),right=link.IndexOf("->",StringComparison.Ordinal),left=link.IndexOf("<-",StringComparison.Ordinal);
                    if(pipe>=0)Add(link[..pipe]);
                    else if(right>=0)Add(link[..right]);
                    else if(left>=0)Add(link[(left+2)..]);
                    else Add(link);
                }
                i=end+2;continue;
            }
            if(At("@@"))
            {
                i+=2;
                int end=s.IndexOf("@@",i,StringComparison.Ordinal);
                if(end<0)return false;
                int sep=s.LastIndexOf(';',end,end-i);
                if(sep>=i)i=sep+1;
                // Only plain, single-style spans qualify.
                var inner=s[i..end];
                if(!inner.Contains('<') && !inner.Contains('['))Add(inner);
                i=end+2;continue;
            }
            int begin=i++;
            while(i<s.Length && s[i] is not ('<' or '[' or '\n' or '\r') && !At("/*") && !At("/%") && !At("@@") && !At("{{{") && !At("\"\"\""))i++;
            var piece=s[begin..i];
            if(piece.Contains("://",StringComparison.Ordinal))continue;
            foreach(var part in Markup.Split(piece))Add(part);
        }
        return true;
    }

    internal static async Task<int> ExportAsync(string path,string output,string target,
        CreatorBatch batch,CancellationToken token,string source,string? previousPack)
    {
        token.ThrowIfCancellationRequested();
        var file=new FileInfo(path);
        if(file.Extension.ToLowerInvariant() is not (".htm" or ".html") || file.Length>MaxInput ||
           file.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("Choose a UTF-8 Twine HTML file up to 64 MiB.");
        var bytes=await File.ReadAllBytesAsync(path,token).ConfigureAwait(false);
        bool created=false;
        try
        {
            using var stream=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            created=true;
            using var previous=previousPack==null ? null : ZipFile.OpenRead(previousPack);
            return await WriteAsync(bytes,stream,target,batch.Translate,token,batch,source,previous).ConfigureAwait(false);
        }
        catch{if(created)File.Delete(output);throw;}
    }

    internal static async Task<int> WriteAsync(byte[] bytes,Stream output,string target,
        Func<string,CancellationToken,Task<string>> translate,CancellationToken token,CreatorBatch? batch=null,string? source=null,ZipArchive? previous=null)
    {
        token.ThrowIfCancellationRequested();
        if(bytes.Length>MaxInput || HyLanguageCatalog.Find(target)?.Code!=target)throw new InvalidDataException();
        string html=Utf8.GetString(bytes);
        var catalog=Scan(html,token);
        var prior=previous==null ? null : ReadPrevious(previous,html,source,target,catalog.Lines,token);
        if(batch!=null)await batch.PrepareAsync(catalog.Lines.Where(text=>prior?.ContainsKey(text)!=true),token).ConfigureAwait(false);
        int reused=0;
        using var runtime=typeof(CreatorTwine).Assembly.GetManifestResourceStream("Twine.Captions.js")!;
        using var reader=new StreamReader(runtime,Utf8);
        string script=await reader.ReadToEndAsync(token).ConfigureAwait(false);
        using var json=new MemoryStream();
        int count=0;
        using(var writer=new Utf8JsonWriter(json))
        {
            writer.WriteStartArray();
            foreach(var text in catalog.Lines)
            {
                token.ThrowIfCancellationRequested();
                string value;
                if(prior!=null && prior.TryGetValue(text,out var existing))
                {
                    value=existing;
                    reused++;
                    batch?.ReportReuse();
                }
                else value=(await translate(text,token).ConfigureAwait(false)).Trim();
                if(value==text || value.Length is 0 or >8192 || value.Any(char.IsControl))continue;
                writer.WriteStartArray();
                writer.WriteStringValue(text);
                writer.WriteStringValue(value);
                writer.WriteEndArray();
                if(writer.BytesCommitted+writer.BytesPending>64*1024*1024)throw new InvalidDataException("Translations too large.");
                count++;
            }
            writer.WriteEndArray();
        }
        if(count==0)throw new InvalidDataException("No usable translations.");
        token.ThrowIfCancellationRequested();
        using var zip=new ZipArchive(output,ZipArchiveMode.Create,true);
        int split=Utf8.GetByteCount(html.AsSpan(0,catalog.Insert));
        using(var page=zip.CreateEntry($"TranslatorLAB-{target}.html",CompressionLevel.Fastest).Open())
        {
            page.Write(bytes,0,split);
            page.Write(Utf8.GetBytes(Marker));
            json.Position=0;
            json.CopyTo(page);
            page.Write(Utf8.GetBytes("</script><script>\n"+script+"\n</script>"));
            page.Write(bytes,split,bytes.Length-split);
        }
        using var report=new StreamWriter(zip.CreateEntry("report.txt").Open(),Utf8);
        report.WriteLine($"Twine 2 / SugarCube 2 · {target}\nPassages: {catalog.Passages}. Excluded: {catalog.Skipped}. Candidates: {catalog.Lines.Count}. Translations: {count}.");
        if(source!=null)report.WriteLine("Source language: "+source);
        report.WriteLine($"Reused: {reused}. Ctrl + Shift + L toggles original text.");
        report.WriteLine("Place the translated HTML beside the original in a test copy. Keep media folders in place. Open the new HTML for translated captions. Dynamic text may stay in the original language. Only open trusted stories. The HTML contains the original game and scripts.");
        token.ThrowIfCancellationRequested();
        return count;
    }
}
