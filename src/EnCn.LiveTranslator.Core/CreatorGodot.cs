using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// Only data files. Never install into a project, execute a script, or load a Godot Variant.
internal sealed class CreatorGodot(string language)
{
    private readonly string locale=language.Replace('-','_');
    private readonly Dictionary<string,string> messages=new(StringComparer.Ordinal);
    private readonly HashSet<string> conflicts=new(StringComparer.Ordinal);
    private int skipped;
    private long chars;
    private bool overflow;

    internal void Add(string key,string? translation,bool csvEscapes=true)
    {
        if(overflow || string.IsNullOrWhiteSpace(translation) || conflicts.Contains(key))return;
        if(string.IsNullOrWhiteSpace(key) || key.Length>16384 || translation.Length>16384 ||
           key.Any(Unsupported) || translation.Any(Unsupported) || key.Contains('\\'))
        {
            skipped++;
            return;
        }
        // Godot's CSV importer unescapes values by default, but not message IDs.
        var value=csvEscapes?Unescape(translation):translation;
        if(messages.TryGetValue(key,out var prior))
        {
            if(prior!=value)
            {
                messages.Remove(key);
                conflicts.Add(key);
            }
            return;
        }
        chars+=key.Length+value.Length;
        if(chars>16*1024*1024 || messages.Count+conflicts.Count>=250000)
        {
            overflow=true;
            messages.Clear();
            return;
        }
        messages.Add(key,value);
    }

    private static bool Unsupported(char c)=>char.IsControl(c) && c is not ('\t' or '\r' or '\n');
    private static string Unescape(string value)=>Regex.Replace(value,@"\\[nrt""\\]",m=>m.Value[1] switch
    {
        'n'=>"\n",'r'=>"\r",'t'=>"\t",_=>m.Value[1].ToString()
    });
    private static string Escape(string s)=>s.Replace("\\","\\\\").Replace("\"","\\\"")
        .Replace("\r","\\r").Replace("\n","\\n").Replace("\t","\\t");

    private static void WritePo(ZipArchive zip,string entry,string locale,
        IReadOnlyDictionary<string,string> rows,CancellationToken token)
    {
        using(var writer=new StreamWriter(zip.CreateEntry(entry).Open(),new UTF8Encoding(false,true)))
        {
            writer.NewLine="\n";
            writer.WriteLine("msgid \"\"\nmsgstr \"\"");
            writer.WriteLine($"\"Language: {locale}\\n\"");
            writer.WriteLine("\"Content-Type: text/plain; charset=UTF-8\\n\"");
            foreach(var (key,value) in rows)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteLine($"\nmsgid \"{Escape(key)}\"\nmsgstr \"{Escape(value)}\"");
            }
        }
    }

    internal void Write(ZipArchive zip,StringBuilder report,string[]? originals,CancellationToken token,
        GodotCompiledCatalog? compiled=null)
    {
        if(overflow){report.AppendLine("Godot PO omitted: catalog size limit.");return;}
        if(messages.Count==0 && skipped==0 && conflicts.Count==0)return;
        report.AppendLine($"Godot PO: {messages.Count} messages, {conflicts.Count} conflicting keys, {skipped} unsupported rows.");
        if(messages.Count==0)return;
        string path=$"TranslatorLAB/{locale}.po";
        // Text resources can be read later by ResourceLoader but are unavailable
        // during startup locale registration. Supply equivalent, data-only PO files.
        var replacements=new List<(string Path,string Locale,IReadOnlyDictionary<string,string> Rows)>();
        if(originals!=null)
        {
            var resolved=new List<string>();
            var visited=new HashSet<string>(StringComparer.Ordinal);
            foreach(string original in originals)
            {
                if(!original.EndsWith(".tres",StringComparison.OrdinalIgnoreCase)){resolved.Add(original);continue;}
                if(!visited.Add(original))continue;
                if(compiled==null || !compiled.TryOriginal(original,out var lang,out var rows) ||
                   rows.Any(p=>string.IsNullOrWhiteSpace(p.Value) || p.Key.Any(Unsupported) ||
                       p.Value.Any(Unsupported) || p.Key.Contains('\\')))
                {
                    originals=null;
                    break;
                }
                if(lang==locale)
                {
                    if(!rows.All(p=>messages.GetValueOrDefault(p.Key)==p.Value)){originals=null;break;}
                    continue;
                }
                string file=$"TranslatorLAB/original-{replacements.Count}.po";
                replacements.Add((file,lang,rows));
                resolved.Add("res://"+file);
            }
            if(originals==null)replacements.Clear();
            else originals=resolved.ToArray();
        }
        if(replacements.Count>0)report.AppendLine($"Godot startup: {replacements.Count} original text resources supplied as PO.");
        string root=originals==null?"Godot/":"Godot/Portable/";
        WritePo(zip,root+path,locale,messages,token);
        foreach(var (file,lang,rows) in replacements)
            WritePo(zip,root+file,lang,rows,token);
        report.AppendLine($"Godot editor: add {root}{path} in Localization > Translations. Check locale, fonts and duplicate keys.");
        if(originals==null)
        {
            report.AppendLine("No portable config: original settings could not be safely extended, an override exists or input is CSV.");
            return;
        }
        using var config=new StreamWriter(zip.CreateEntry(root+"override.cfg").Open(),new UTF8Encoding(false,true));
        config.WriteLine("[internationalization]");
        config.WriteLine($"locale/test=\"{locale}\"");
        config.Write($"locale/translations=PackedStringArray(\"res://{path}\"");
        foreach(var resource in originals)config.Write($", \"{resource}\"");
        config.WriteLine(")");
        report.AppendLine($"Godot 4 optional copy test: retained {originals.Length} translation paths. Only for standard translation keys and enabled overrides.");
        report.AppendLine("Copy the contents of Godot/Portable into a separate copy beside the executable. Never overwrite an existing override.cfg or TranslatorLAB folder. Launch from that folder. Remove both added items to revert. Custom translation systems may ignore this pack.");
        report.AppendLine("仅供 Godot 4 标准翻译项目副本测试。把 Godot/Portable 里的两项放到副本的程序旁，从该目录启动。如果已有 override.cfg 或 TranslatorLAB 目录，请勿覆盖。移除新增的两项可还原。自定义翻译系统可能不生效。");
    }

    // Read only ECFG framing, one boolean and one packed string array. All other
    // properties are skipped by length, including objects and executable resources.
    internal static string[]? OriginalPaths(byte[] bytes,bool live=false)
    {
        try
        {
            using var input=new MemoryStream(bytes,false);
            using var b=new BinaryReader(input);
            var utf8=new UTF8Encoding(false,true);
            if(b.ReadUInt32()!=0x47464345)return null;
            uint count=b.ReadUInt32();
            if(count>65536)return null;
            string[]? paths=null;
            for(uint i=0;i<count;i++)
            {
                int length=b.ReadInt32();
                if(length is <1 or >4096 || length>input.Length-input.Position)return null;
                var key=utf8.GetString(b.ReadBytes(length));
                int size=b.ReadInt32();
                if(size<0 || size>input.Length-input.Position || key.Contains('\0'))return null;
                long end=input.Position+size;
                if(key=="application/config/disable_project_settings_override")
                {
                    if(size!=8 || b.ReadInt32()!=1 || b.ReadInt32()!=0)return null;
                }
                else if(live && key=="autoload/EnCnLiveTranslator")return null;
                else if(!live && key=="internationalization/locale/translations")
                {
                    if(paths!=null || size<8 || b.ReadInt32()!=34)return null;
                    int n=b.ReadInt32();
                    if(n is <0 or >512)return null;
                    paths=new string[n];
                    for(int j=0;j<n;j++)
                    {
                        int len=b.ReadInt32();
                        if(len is <2 or >1024 || len>end-input.Position)return null;
                        var raw=b.ReadBytes(len);
                        if(raw[^1]!=0)return null;
                        string path=utf8.GetString(raw,0,len-1);
                        if(!Regex.IsMatch(path,@"\Ares://[\p{L}\p{N}_./ -]+\.(?:translation|tres|po|mo)\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking)
                           || path.Contains("..") || path.Contains("/./") || path[6..].Contains("//"))return null;
                        paths[j]=path;
                        input.Position+=(4-len%4)%4;
                    }
                }
                else
                {
                    if((!live && key.StartsWith("internationalization/locale/translations.",StringComparison.Ordinal)) ||
                       key.StartsWith("application/config/disable_project_settings_override.",StringComparison.Ordinal))return null;
                    input.Position=end;
                }
                if(input.Position!=end)return null;
            }
            return input.Position==input.Length ? paths??[] : null;
        }
        catch(Exception e) when(e is EndOfStreamException or DecoderFallbackException){return null;}
    }
}
