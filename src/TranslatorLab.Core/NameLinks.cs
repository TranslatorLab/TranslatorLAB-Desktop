using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Only retain actual source references. Detached history views must not pin the
// coordinator, the provider, or a second copy of the translation database.
internal sealed class NameLinks
{
    internal sealed class Row
    {
        internal readonly Dictionary<string,int> Counts=new(StringComparer.OrdinalIgnoreCase);
        internal HashSet<string>? Questions;
    }

    internal readonly Dictionary<(string Kind,string Source),Row> Rows=new();
    private readonly Dictionary<string,string> _cast=new(StringComparer.OrdinalIgnoreCase);
    private readonly Regex _names;
    internal string Layer { get; }
    internal string Language { get; }
    internal string Target { get; }
    private const string Left=@"(?<![a-zA-Z0-9_'’\-])";
    private const string Right=@"(?:(?![a-zA-Z0-9_'’\-])|(?=['’]s(?![a-zA-Z0-9_])))";
    private const RegexOptions Flags=RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    internal NameLinks(IEnumerable<string> speakers,string language,string target,string layer)
    {
        Language=language;
        Target=target;
        Layer=layer;
        foreach (var label in speakers)
            if (GameNameTerminology.IsUnambiguousLabel(label))
                _cast.TryAdd(label,label);
        // Match the longest declaration first. The word boundary is Latin:
        // an untranslated English name often touches a Chinese character.
        var alternatives=_cast.Keys.OrderByDescending(n=>n.Length).Select(Regex.Escape);
        _names=new Regex(Left+"(?:"+string.Join("|",alternatives)+")"+Right,Flags);
    }

    internal bool Eligible(string name) => _cast.ContainsKey(name);

    internal void Add(string kind,string text,string previous="")
    {
        if (_cast.Count==0 || text.Length is 0 or >32768) return;
        text=TextIdentity.Canonicalize(text);
        if (!Rows.TryGetValue((kind,text),out var row))
        {
            var masked=RenPyTextProtector.Protect(text,renPySyntax:true);
            var visible=Visible(masked);
            foreach (var match in _names.EnumerateMatches(visible))
            {
                row??=new();
                var name=_cast[visible.Substring(match.Index,match.Length)];
                row.Counts[name]=row.Counts.GetValueOrDefault(name)+1;
            }
            if (row==null) return;
            Rows.Add((kind,text),row);
        }
        if (kind=="menu" && previous.Length>0)
            (row.Questions??=new(StringComparer.Ordinal)).Add(previous);
    }

    // Keep every control in its original position. NUL cannot occur in a
    // displayable cache value and has no word-boundary semantics.
    private static string Visible(ProtectedText p)
    {
        if (p.Tokens.Count==0) return p.Text;
        var result=new System.Text.StringBuilder(p.Text.Length);
        int start=0;
        foreach (var tag in p.Tokens.Keys)
        {
            int at=p.Text.IndexOf(tag,start,StringComparison.Ordinal);
            if (at<0) return "";
            result.Append(p.Text,start,at-start).Append('\0');
            start=at+tag.Length;
        }
        return result.Append(p.Text,start,p.Text.Length-start).ToString();
    }

    private static string? Restore(string text,ProtectedText p)
    {
        var pieces=text.Split('\0');
        if (pieces.Length!=p.Tokens.Count+1) return null;
        var result=new System.Text.StringBuilder(pieces[0]);
        int n=0;
        foreach (var tag in p.Tokens.Keys) result.Append(tag).Append(pieces[++n]);
        return RenPyTextProtector.Restore(result.ToString(),p);
    }

    internal static bool SafeLabel(string value) => value.Length<=48 && TranslationCache.SimpleLabel(value)
        && !value.Contains("  ",StringComparison.Ordinal) && value.Trim()==value;

    // Legacy translations have no marker metadata. Require the same number of
    // visible mentions on both sides. A repeated or overlapping spelling is
    // not proof that a substring in an unrelated word is a name.
    internal static string? Rewrite(string source,string translation,string name,int count,string prior,string value)
    {
        if (translation.Length is 0 or >32768 || translation.Contains('\0') || !SafeLabel(value)
            || !SafeLabel(prior) || count<1) return null;
        bool oldHan=prior.Any(c=>c is >= '\u3400' and <= '\u9fff');
        var marked=RenPyTextProtector.Protect(translation,renPySyntax:true);
        var visible=Visible(marked);
        var original=Left+Regex.Escape(name)+Right;
        var old=oldHan ? Regex.Escape(prior) : Left+Regex.Escape(prior)+Right;
        if (oldHan && prior.Length==1) old=@"(?<![\u3400-\u9fff])"+old+@"(?![\u3400-\u9fff])";
        int hits=0;
        var changed=Regex.Replace(visible,"(?:"+old+"|"+original+")",_=>{ hits++; return value; },Flags);
        if (hits!=count || changed==visible || Restore(changed,marked) is not {} result
            || result.Length>32768 || !RenPyTextProtector.HasSameRenPyControls(source,result,checkTemplateTags:true)) return null;
        return result;
    }

    internal string RestoreEcho(string kind,string text,string translation,TranslationCache cache)
    {
        if (kind is not ("dialogue" or "menu") || !Rows.TryGetValue((kind,text),out var row)) return translation;
        foreach (var (name,count) in row.Counts)
        {
            if (!translation.Contains(name,StringComparison.OrdinalIgnoreCase)
                || cache.UniformName(Language,Target,Layer,name) is not {} owner
                || !owner.Text.Any(c=>c is >= '\u3400' and <= '\u9fff')) continue;
            translation=Rewrite(text,translation,name,count,owner.Text,owner.Text)??translation;
        }
        return translation;
    }
}
