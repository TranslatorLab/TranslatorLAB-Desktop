using System.Text;
using System.Text.Json;
namespace EnCn.LiveTranslator.App;

// Only resolve unambiguous OCR lookalikes in complete lines.
internal sealed class UnityCaptionIndex
{
    private readonly Dictionary<string,string?> entries=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string?> pauses=new(StringComparer.Ordinal);
    private int characters;
    internal int Count {get;private set;}
    internal bool AtLimit=>entries.Count>=100000 || characters>=8_000_000;

    private static string? Key(string text)
    {
        if(text.Length is <12 or >360 || text.IndexOfAny(['<','>','{','}','[',']','\\','/','_','=','@','#','$','%','\u0060'])>=0)return null;
        var key=new StringBuilder(text.Length);
        int letters=0;
        bool space=false;
        foreach(char c in text)
        {
            if(char.IsWhiteSpace(c)){space=key.Length>0;continue;}
            if(char.IsControl(c) || char.IsSurrogate(c))return null;
            if(space){key.Append(' ');space=false;}
            if(char.IsLetter(c))letters++;
            key.Append(c switch
            {
                'I' or 'l' or '|'=>'l',
                '’' or '‘'=>'\'',
                '“' or '”'=>'"',
                _=>c
            });
        }
        return letters<10?null:key.ToString();
    }

    private static string? PauseKey(string result)
    {
        // Repeated dots in dialogue often become fewer dots or several
        // fragments on adjacent OCR lines. Never discard a question mark,
        // exclamation mark, single period, or a numeric range.
        if(!result.Contains("..",StringComparison.Ordinal) && !result.Contains('…') &&
            !result.Contains(". .",StringComparison.Ordinal))return null;
        var normalized=new StringBuilder(result.Length);
        for(int i=0;i<result.Length;)
        {
            if(result[i] is not ('.' or '…')){normalized.Append(result[i++]);continue;}
            int start=i,dots=0;
            while(i<result.Length && result[i] is '.' or '…' or ' ')
            {
                if(result[i]=='.')dots++;
                if(result[i]=='…')dots+=3;
                i++;
            }
            if(dots<2 || start>0 && char.IsDigit(result[start-1]) || i<result.Length && char.IsDigit(result[i]))
            {
                normalized.Append(result,start,i-start);
                continue;
            }
            if(normalized.Length>0 && normalized[^1]==' ')normalized.Length--;
            normalized.Append("...");
        }
        return normalized.ToString();
    }

    internal void Add(string text)
    {
        if(AtLimit || text.Contains('|') || Key(text) is not {} key)return;
        var source=text.ReplaceLineEndings(" ");
        // A looser pause match must never make an exact punctuation
        // match ambiguous. Track collisions separately in the fallback.
        if(PauseKey(key) is {} pause)
        {
            if(!pauses.TryGetValue(pause,out var previous))
            {
                pauses.Add(pause,source);
                characters+=pause.Length;
            }
            else if(previous!=source)pauses[pause]=null;
        }
        if(entries.TryGetValue(key,out var existing))
        {
            if(existing!=null && existing!=source){entries[key]=null;Count--;}
            return;
        }
        entries.Add(key,source);
        characters+=key.Length+source.Length;
        Count++;
    }

    private string? Lookup(string key)
    {
        if(entries.TryGetValue(key,out var value))return value;
        return PauseKey(key) is {} pause?pauses.GetValueOrDefault(pause):null;
    }

    internal string Resolve(string text)
    {
        if(text.Length>1600 || Count==0)return text;
        if(Key(text) is {} full && Lookup(full) is {} match)
        {
            // Keep a correct reading untouched, including the player's line breaks.
            return SameGlyphs(text,match)?text:match;
        }
        if(!text.Contains('\n'))return text;
        return string.Join('\n',text.Split('\n').Select(line=>
            Key(line) is {} key && Lookup(key) is {} value && !SameGlyphs(line,value) ? value : line));
    }

    private static bool SameGlyphs(string a,string b)
    {
        return a==b || a.Where(c=>!char.IsWhiteSpace(c)).SequenceEqual(b.Where(c=>!char.IsWhiteSpace(c)));
    }
}

// Shared by the exporter, the standalone viewer and its headless tests.
internal sealed class CaptionLookup
{
    internal const string FileName="TranslatorLAB-captions.json";
    private readonly UnityCaptionIndex index=new();
    private readonly Dictionary<string,string> entries=new(StringComparer.Ordinal);
    public string Source {get;}
    public string Target {get;}
    public string Project {get;}
    public int Count=>entries.Count;
    internal IEnumerable<KeyValuePair<string,string>> Pairs=>entries;
    internal static string Normalize(string value)=>string.Join(" ",value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
    internal CaptionLookup(Stream input)
    {
        using var doc=JsonDocument.Parse(input,new JsonDocumentOptions{MaxDepth=3});
        var root=doc.RootElement;
        Source=root.GetProperty("source").GetString()??"";
        Target=root.GetProperty("target").GetString()??"";
        Project=root.GetProperty("project").GetString()??"";
        if(root.GetProperty("format").GetString()!="TranslatorLAB-Captions-1" ||
            Source.Length is <2 or >24 || Target.Length is <2 or >24 || Source==Target ||
            Project.Length is 0 or >260)throw new InvalidDataException();
        foreach(var pair in root.GetProperty("entries").EnumerateObject())
        {
            var key=pair.Name;
            var value=pair.Value.GetString();
            if(entries.Count>=100000 || key.Length is 0 or >512 || Normalize(key)!=key ||
               string.IsNullOrWhiteSpace(value) || value.Length>2048 || value.Any(char.IsControl) ||
               !entries.TryAdd(key,value))throw new InvalidDataException("Invalid caption entry.");
            index.Add(key);
        }
        if(Count==0)throw new InvalidDataException();
    }

    internal bool Exact(string text,out string? result)=>entries.TryGetValue(text,out result);
    internal string Translate(string text)
    {
        if(text.Length>1600)return "";
        string? Match(string key)=>entries.GetValueOrDefault(key)??entries.GetValueOrDefault(index.Resolve(key));
        if(Match(Normalize(text)) is {} whole)return whole;
        var lines=text.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if(lines.Length>80)return "";
        var result=new List<string>();
        for(int i=0;i<lines.Length;)
        {
            int n=Math.Min(6,lines.Length-i);
            for(;n>0;n--)
            {
                var candidate=Normalize(string.Join(" ",lines,i,n));
                if(Match(candidate) is not {} found)continue;
                result.Add(found);
                break;
            }
            if(n==0)result.Add(lines[i]);
            i+=Math.Max(1,n);
        }
        return string.Join("\n",result);
    }
}
