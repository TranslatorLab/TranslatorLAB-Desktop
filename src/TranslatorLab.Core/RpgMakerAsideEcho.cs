using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Only complete RPG Maker narration frames expose their bracketed body.
// Generic dialogue checks must continue to treat arbitrary brackets as slots.
internal static class RpgMakerAsideEcho
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Prose = new(@"\A\\\.\[\.\.\.[A-Z](?:[A-Za-z ,.-]|['’][A-Za-z])+\.\.\.\]\z",Options);
    private static readonly Regex Draft = new(@"\A\\\.\[\.\.\.(?:[\u3400-\u9fff，。！？、…]|\.\.\.)+\]\z",Options);
    private static readonly Regex Word = new("[A-Za-z]+",Options);
    private static readonly Regex Han = new(@"[\u3400-\u9fff]+",Options);
    private const string Markers = "我你他她它这那的了着过是有在没不也都还会能要应可想被把让给就才又";
    private sealed record Witness(string Source,string Target,string[] Words,bool Repeated);

    // An empty target contributes source context for recognizing a character,
    // never a vote. Count at most once per normalized source in one event page.
    internal static HashSet<string> Detect(IEnumerable<(string Source,string Target)> lines)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var asides = lines.Where(x => x.Source.Length is >= 28 and <= 512 && Prose.IsMatch(x.Source)
            && RpgMakerTextSyntax.TryPausedAside(x.Source,out _,out _)).ToArray();
        if (asides.Count(x=>x.Target.Contains('我')) < 12) return result;
        var context = asides.Select(x=>x.Source).ToArray();
        var names = new Dictionary<string,bool>(StringComparer.Ordinal);
        bool Named(string word)
        {
            if (word.Length > 16 || word.AsSpan(1).ContainsAnyInRange('A','Z')) return false;
            if (!names.TryGetValue(word,out var name))
                names[word] = name = RpgMakerPausedVoice.IsAddress(word,context);
            return name;
        }
        var groups = new Dictionary<string,Dictionary<string,Witness>>(StringComparer.Ordinal);
        foreach (var (source,target) in asides)
        {
            if (target.Length is < 14 or > 1024 || !target.Contains('我') || !Draft.IsMatch(target)) continue;
            var words = Word.Matches(source).Select(m=>m.Value).ToArray();
            if (words.Length < 6 || !(words[0] is "He" or "She" or "They" || Named(words[0])
                || words[0] is "With" or "After" or "Before" or "By" or "At" or "In" or "On" && Named(words[1]))) continue;
            for (int i=0;i<words.Length;i++) words[i]=words[i].ToLowerInvariant();
            if (words.Sum(w=>w.Length)<18 || words.Distinct().Count()<5
                || words.Any(w=>w is "i" or "me" or "my" or "mine" or "myself" or "we" or "us" or "our" or "ours" or "ourselves"
                    or "you" or "your" or "yours" or "yourself" or "yourselves" or "thou" or "thee" or "thy" or "thine")
                || !words.Any(w=>w is "he" or "she" or "him" or "her" or "his" or "hers" or "himself" or "herself"
                    or "they" or "them" or "their" or "theirs" or "themselves")) continue;
            // Prefixes of whole Han runs only. Do not match inside a clause,
            // a collective or a possessive such as 让我来, 我们 or 我的朋友.
            var counts = new Dictionary<string,int>(StringComparer.Ordinal);
            foreach(var run in Han.EnumerateMatches(target))
            {
                if (run.Length is < 7 or > 40 || target[run.Index]!='我'
                    || "们們的等方国家國乡鄉军軍队隊村市省院校司社局厂廠部店馆館来來".Contains(target[run.Index+1])) continue;
                var phrase=target.Substring(run.Index,7);
                if (phrase.Distinct().Count()<6 || phrase.Intersect(Markers).Count()<3) continue;
                counts[phrase]=counts.GetValueOrDefault(phrase)+1;
            }
            foreach(var (phrase,count) in counts)
            {
                if (!groups.TryGetValue(phrase,out var group)) groups[phrase]=group=new(StringComparer.Ordinal);
                group.TryAdd(string.Join(' ',words),new(source,target,words,count>1));
            }
        }
        foreach (var group in groups.Values)
        {
            var hits=group.Values;
            if (hits.Count<12 || hits.Count(h=>h.Repeated)<2 || hits.Select(h=>h.Target).Distinct().Count()<8
                || hits.Select(h=>h.Words[0]).Distinct().Count()<5
                || hits.Select(h=>(h.Words[0],h.Words[1],h.Words[2])).Distinct().Count()<12) continue;
            var pairs = new Dictionary<(string,string),int>();
            foreach (var hit in hits)
                foreach (var pair in hit.Words.Zip(hit.Words.Skip(1)).Distinct())
                    pairs[pair]=pairs.GetValueOrDefault(pair)+1;
            if (pairs.Values.Max()*3<=hits.Count) result.UnionWith(hits.Select(h=>h.Source));
        }
        return result;
    }
}
