using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A single letter in "road I." can be interpreted as a pronoun. A model
// sees an unambiguous token; the display, stream and cache see the letter.
// Limit this to explicit English location labels with a known right boundary.
internal sealed class LocationCodes
{
    private const string Place=@"(?i:road|route|gate|platform|sector|building|checkpoint|locker|room|terminal|hangar|zone|hall|corridor|exit|entrance)";
    private static readonly Regex Label=new(
        @"\b"+Place+@"[ \t]+(?<code>[A-Z])(?=$|[,\.:;!?\)\]\r\n]|\[V[0-9]{3,7}\]|[ \t]+(?i:to|and|or|through)[ \t]+(?:the[ \t]+)?"+Place+@"[ \t]+[A-Z]\b)",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    private static readonly Regex Token=new(@"QX[0-9]+",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking);
    private readonly string[] letters;
    internal string Masked {get;}
    internal TranslationRequestItem Fallback {get;}

    private LocationCodes(string text,MatchCollection matches)
    {
        letters=matches.Select(m=>m.Groups["code"].Value).ToArray();
        string Replace(Func<int,string> marker)
        {
            int i=0;
            return Label.Replace(text,m=>m.Value[..^1]+marker(i++));
        }
        Masked=Replace(i=>"QX"+(71+i));
        Fallback=new("location","dialogue",Replace(i=>"__LOC_"+i+"__"),ProtectedPlaceholderPrefix:"__LOC_");
    }

    internal static LocationCodes? Create(string text,string language)
    {
        if(language is not ("en" or "auto") || text.Length is <5 or >380 ||
            !text.Any(char.IsAsciiLetterUpper) || !text.Contains(' ') ||
            text.Contains("QX",StringComparison.OrdinalIgnoreCase) || text.Contains("__LOC_",StringComparison.Ordinal))return null;
        var matches=Label.Matches(text);
        return matches.Count is >0 and <=8 ? new(text,matches) : null;
    }

    internal string? Restore(string translated)
    {
        // Do not let a missing, duplicated or invented token enter a cache.
        if(translated.Length>8000 || Token.Matches(translated).Count!=letters.Length)return null;
        for(int i=0;i<letters.Length;i++)
        {
            string marker="QX"+(71+i);
            int at=translated.IndexOf(marker,StringComparison.OrdinalIgnoreCase);
            if(at<0 || at>0 && char.IsAsciiLetterOrDigit(translated[at-1]) ||
                at+marker.Length<translated.Length && char.IsAsciiLetterOrDigit(translated[at+marker.Length]))return null;
            translated=translated.Remove(at,marker.Length).Insert(at,letters[i]);
        }
        return translated.Contains("QX",StringComparison.OrdinalIgnoreCase)?null:translated;
    }

    internal string RestoreFallback(string translated)
    {
        for(int i=0;i<letters.Length;i++)
            translated=translated.Replace("__LOC_"+i+"__",letters[i],StringComparison.Ordinal);
        return translated;
    }

    internal bool PreservedIn(string translated)
    {
        foreach(var group in letters.GroupBy(x=>x[0]))
        {
            int count=0;
            for(int i=0;i<translated.Length;i++)
                if(translated[i]==group.Key && (i==0 || !char.IsAsciiLetterOrDigit(translated[i-1])) &&
                   (i+1==translated.Length || !char.IsAsciiLetterOrDigit(translated[i+1])))count++;
            if(count<group.Count())return false;
        }
        return true;
    }
}
