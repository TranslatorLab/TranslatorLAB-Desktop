using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// Local-only projection. The journal stores folded placeholders, never the key labels
// or formatting parameters. Each original line supplies its own expansion on replay.
internal sealed record CreatorRenPyContext(string Input,string[] Keys)
{
    internal const string WaitPrefix="\0renpy-pause-v1:";
    internal const string WaitKind="renpy-pause";
    internal const string KeyPrefix="\0renpy-keys-v1:";
    internal const string First="__RPT_0000__";
    private static readonly Regex Command=new(@"\b(?:press|hold|hit|tap|release|push|use|click)\b",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static readonly Regex PlainPrompt=new(
        @"\b(?i:press|hold|tap|release) +(?:the +)?['""]?(?<key>Enter|Return|Shift|Alt|Ctrl|Control|Tab|Spacebar|Space|Backspace|Esc|Escape|Delete|Insert|Home|End|F[1-9][0-9]?|[A-Z0-9]{2,12})['""]?(?: +(?i:key))?(?: +(?i:to)\b|[.!?]|\z)",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static readonly Regex Key=new(@"\A(?:[A-Z0-9]|F(?:[1-9]|1[0-9]|2[0-4])|Enter|Return|Shift|Alt|Ctrl|Control|Tab|Space(?:bar)?|Backspace|Esc(?:ape)?|Delete|Insert|Home|End|Page (?:Up|Down)|Left|Right|Up|Down|Caps Lock|Num Lock|Arrow (?:Left|Right|Up|Down))\z",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static readonly Regex Wait=new(@"\A\{w(?:=(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+))?\}\z",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static readonly Regex Ellipsis=new(@"…+|\.{3,}",RegexOptions.NonBacktracking);

    internal static CreatorRenPyContext? TryCreate(ProtectedText p)
    {
        if(!p.RenPySyntax || p.Tokens.Count>8 || p.Text.Length>400 ||
           p.PlaceholderPrefix!="__RPT_" || p.Text.AsSpan().IndexOfAny("[{⟦⟧\r\n")>=0)return null;
        if(p.Tokens.Count==0)
        {
            if(p.Text.Length<7 || p.Text.AsSpan().IndexOfAny("PpHhTtRr")<0)return null;
            var match=PlainPrompt.Match(p.Text);
            if(!match.Success || match.NextMatch().Success)return null;
            var key=match.Groups["key"];
            if(!Key.IsMatch(key.Value))return null;
            return new(KeyPrefix+p.Text[..key.Index]+First+p.Text[(key.Index+key.Length)..],[key.Value]);
        }
        var tags=p.Tokens.Values.ToArray();
        if(tags.Length==1 && Wait.IsMatch(tags[0]))
        {
            var parts=p.Text.Split(First,StringSplitOptions.None);
            if(parts.Length!=2 || !parts.All(s=>s.Any(char.IsLetter)))return null;
            var masked=PauseMask(p.Text);
            // Do not let stray dots coalesce into a new ellipsis if the model drops the pause.
            if(masked.Contains(".…",StringComparison.Ordinal) || masked.Contains("….",StringComparison.Ordinal))
                return null;
            var matches=Ellipsis.Matches(masked);
            return matches.Count==1 && matches[0].Value=="…" ? new(WaitPrefix+p.Text,[]) : null;
        }
        if(tags.Length%2!=0 || !tags[0].StartsWith('{'))return null;
        var pieces=p.Text.Split(p.Tokens.Keys.ToArray(),StringSplitOptions.None);
        if(pieces.Length!=tags.Length+1 || !Command.IsMatch(pieces[0]))return null;
        var keys=new string[tags.Length/2];
        var folded=new StringBuilder(pieces[0]);
        for(int i=0;i<tags.Length;i+=2)
        {
            if(!tags[i].StartsWith('{') || !tags[i].EndsWith('}'))return null;
            string open=tags[i][..tags[i].IndexOfAny(['=','}'])];
            if(open is not ("{b" or "{u" or "{i" or "{color" or "{size") ||
                tags[i+1]!="{/"+open[1..]+"}" || !Key.IsMatch(pieces[i+1]))return null;
            // Ordinary emphasized words in dialogue are not necessarily key labels.
            if(pieces[i+1].All(char.IsLower) && pieces[i+1].Length>1)return null;
            keys[i/2]=$"__RPT_{i:D4}__"+pieces[i+1]+$"__RPT_{i+1:D4}__";
            folded.Append($"__RPT_{i/2:D4}__").Append(pieces[i+2]);
        }
        return new(KeyPrefix+folded,keys);
    }

    internal string Expand(string value)
    {
        for(int i=Keys.Length-1;i>=0;i--)
            value=value.Replace($"__RPT_{i:D4}__",Keys[i],StringComparison.Ordinal);
        return value;
    }

    private static (int Start,int End) PauseSpan(string text)
    {
        int start=text.IndexOf(First,StringComparison.Ordinal),end=start+First.Length;
        if(text.AsSpan(0,start).EndsWith("..."))start-=3;
        else if(text.AsSpan(0,start).EndsWith("…"))start--;
        if(text.AsSpan(end).StartsWith("..."))end+=3;
        else if(text.AsSpan(end).StartsWith("…"))end++;
        return (start,end);
    }

    internal static string PauseMask(string text)
    {
        var (start,end)=PauseSpan(text);
        return text[..start]+"…"+text[end..];
    }

    internal static string? RestorePause(string text,string value)
    {
        if(value.Length>32768 || value.AsSpan().IndexOfAny("⟦⟧")>=0)return null;
        var m=Ellipsis.Match(value);
        if(!m.Success || m.NextMatch().Success || m.Length>6)return null;
        string before=value[..m.Index],after=value[(m.Index+m.Length)..];
        if(!before.Any(char.IsLetter) || !after.Any(char.IsLetter))return null;
        var (start,end)=PauseSpan(text);
        return before+text[start..end]+after;
    }
}
