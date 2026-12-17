namespace EnCn.LiveTranslator.App;

internal interface ILocalRenPySentenceProvider : ITranslationProvider { }

// Local project exports only. Keep the expressions on this side of the
// provider boundary. A separate journal key avoids reusing split drafts.
internal sealed record CreatorRenPySentence(string Masked,string[] Tokens,string? Pause=null)
{
    internal const string Prefix="\0renpy-whole-v1:";
    internal const string Kind="renpy-whole";

    internal static bool Eligible(ProtectedText p) =>
        p.RenPySyntax && p.Text.Length<=400 && p.Tokens.Count is >=1 and <=4 &&
        p.PlaceholderPrefix=="__RPT_" && p.Text.AsSpan().IndexOfAny("[{⟦⟧\r\n")<0 &&
        (p.Tokens.Values.All(t=>t.Length>2 && t[0]=='[' && t[1]!='[' && t[^1]==']') ||
         p.Tokens.Values.All(t=>t.Length==4 && RenPyTextProtector.QuotedSlot(t,0))) &&
        p.Text.Split(p.Tokens.Keys.ToArray(),StringSplitOptions.None).Any(s=>s.Any(char.IsLetter));

    // Only short, quoted English inventory prompts provide enough evidence
    // to disambiguate "chest". Leave dialogue and ordinary [variables] alone.
    internal static string ModelInput(ProtectedText p,string language)
    {
        if(language is not ("en" or "auto") || p.Tokens.Count is <1 or >2 ||
           !p.Tokens.Values.All(t=>t.Length==4 && RenPyTextProtector.QuotedSlot(t,0)))return p.Text;
        string line=p.Text;
        if(line.EndsWith('.') || line.EndsWith('!'))line=line[..^1];
        if(p.Tokens.Count==1 && line is "You found __RPT_0000__ in the chest"
            or "Put __RPT_0000__ in the chest" or "Take __RPT_0000__ from the chest")
            return p.Text.Replace("the chest","the storage chest",StringComparison.Ordinal);
        if(p.Tokens.Count==2 && line=="Bring __RPT_0000__ to __RPT_0001__")
            return "Deliver"+p.Text[5..];
        return p.Text;
    }

    internal static CreatorRenPySentence Create(string text)
    {
        var tokens=new List<string>();
        for(int i=0;i<4;i++)
        {
            string token=$"__RPT_{i:D4}__";
            if(!text.Contains(token,StringComparison.Ordinal))break;
            tokens.Add(token);
            text=text.Replace(token,$"⟦{i}⟧",StringComparison.Ordinal);
        }
        if(tokens.Count==0 || text.Contains("__RPT_",StringComparison.Ordinal))
            throw new InvalidDataException("Invalid protected sentence.");
        return new(text,tokens.ToArray());
    }

    internal string? Restore(string value)
    {
        if(string.IsNullOrWhiteSpace(value) || value.Length>32768 || !value.Any(char.IsLetter)
            || RenPyTextProtector.Protect(value,renPySyntax:true).Tokens.Count!=0 || value.Contains("__RPT_",StringComparison.Ordinal)
            || value.AsSpan().IndexOfAny("[{\r\n")>=0) return null;
        if(Pause!=null)return CreatorRenPyContext.RestorePause(Pause,value);
        int cursor=0;
        for(int i=0;i<Tokens.Length;i++)
        {
            string marker=$"⟦{i}⟧";
            int pos=value.IndexOf(marker,cursor,StringComparison.Ordinal);
            if(pos<0 || value.AsSpan(cursor,pos-cursor).IndexOfAny('⟦','⟧')>=0)return null;
            cursor=pos+marker.Length;
        }
        if(value.AsSpan(cursor).IndexOfAny('⟦','⟧')>=0)return null;
        for(int i=0;i<Tokens.Length;i++)value=value.Replace($"⟦{i}⟧",Tokens[i],StringComparison.Ordinal);
        return value;
    }
}
