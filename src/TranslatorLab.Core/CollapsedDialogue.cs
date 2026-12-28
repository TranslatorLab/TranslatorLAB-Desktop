using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// One chapter at a time. Detect a sentence inserted into otherwise distinct
// translations, not a repeated reply, an unchanged speaker or a source refrain.
internal static class CollapsedDialogue
{
    private static readonly Regex Controls = new(
        @"\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex EnglishWord = new("[a-zA-Z]+", RegexOptions.CultureInvariant);

    private static readonly Regex SentenceEnds = new(@"[?!.。？！]+", RegexOptions.CultureInvariant);
    private static readonly Regex ClauseEnds = new(@"[?!.。？！…]+", RegexOptions.CultureInvariant);
    private static readonly Regex HanRun = new(@"[\u3400-\u9fff]+", RegexOptions.CultureInvariant);
    // Standalone names, chants and sound effects rarely carry a pronoun,
    // aspect particle or common grammatical marker. A missed case is safer
    // than scheduling a valid name or repeated motto for replacement.
    private const string SentenceMarkers = "我你他她它这那的了着过是有在没不也都还会能要应可想被把让给就才又";
    private sealed record Evidence(string Source, string[] Words, string Target, bool First, bool Repeated);

    internal static HashSet<string> Detect(IEnumerable<(string Source, string Target)> lines)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var bySentence = new Dictionary<string, Dictionary<string, Evidence>>(StringComparer.Ordinal);
        var ordered = lines as IReadOnlyList<(string Source, string Target)> ?? lines.ToArray();
        foreach (var (source, target) in ordered)
        {
            if (source is not { Length: >= 18 and <= 4096 } || target is not { Length: >= 6 and <= 8192 }
                || !target.Contains('。')) continue;
            if (SourceWords(source) is not { } words) continue;
            var key = string.Join(' ', words);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var text = target.Trim();
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] is not ('。' or '！' or '？' or '!' or '?' or '\r' or '\n')) continue;
                var part = text.AsSpan(start, i - start).Trim();
                start = i + 1;
                if (text[i] != '。' || part.Length is < 5 or > 40
                    || part.IndexOfAnyExceptInRange('\u3400', '\u9fff') >= 0 || part.IndexOfAny(SentenceMarkers) < 0) continue;
                var sentence = part.ToString();
                if (sentence.Distinct().Count() < 4) continue;
                counts[sentence] = counts.GetValueOrDefault(sentence) + 1;
            }
            foreach (var (sentence, count) in counts)
            {
                if (!bySentence.TryGetValue(sentence, out var bucket))
                    bySentence.Add(sentence, bucket = new(StringComparer.Ordinal));
                bool first = text.StartsWith(sentence + "。", StringComparison.Ordinal);
                bucket.TryAdd(key, new(source, words, text, first, count > 1));
            }
        }
        ILookup<string, int>? positions = null;
        foreach (var (sentence, bucket) in bySentence)
        {
            if (bucket.Count < 20) continue;
            var hits = bucket.Values;
            if (!Diverse(hits, clause: false)) continue;
            // Even a badly affected chapter can contain a genuine use of
            // this exact sentence. Require evidence on the row itself.
            string phrase = sentence + "。";
            foreach (var row in hits)
            {
                if (row.Repeated || Balance(row.Source) == 0 && Balance(row.Target) < 0
                    || row.Target == phrase && row.Words.Length >= 14 && row.Source.Length >= phrase.Length * 8
                    || SentenceEnds.Count(Controls.Replace(row.Target, " ")) >
                       Math.Max(1, SentenceEnds.Count(Controls.Replace(row.Source, " "))))
                    result.Add(row.Source);
            }
            if (sentence.Length < 7) continue;
            var witnesses = hits.Where(x => Balance(x.Source) == 0 && Balance(x.Target) < 0)
                .Select(x => x.Source).ToHashSet(StringComparer.Ordinal);
            if (witnesses.Count < 20) continue;
            // Only walk near the confirmed positions. Reuse this index
            // across sentences, including repeated appearances of a line.
            positions ??= ordered.Select((row, i) => (row.Source, i))
                .ToLookup(p => p.Source, p => p.i, StringComparer.Ordinal);
            IncludeDamagedNeighbors(ordered, positions, witnesses, phrase, result);
        }
        if (ordered.Count >= 20) IncludeRepeatedClauses(ordered, result);
        return result;
    }

    private static string[]? SourceWords(string source)
    {
        var plain = Controls.Replace(source, " ");
        if (plain.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c))) return null;
        var words = EnglishWord.Matches(plain).Select(m => m.Value.ToLowerInvariant()).ToArray();
        return words.Length >= 6 && words.Sum(w => w.Length) >= 18 && words.Distinct().Count() >= 5 ? words : null;
    }

    private static bool Diverse(IReadOnlyCollection<Evidence> hits, bool clause)
    {
        // Exclude fixed greetings, refrains and templates differing only in slots.
        if (hits.Count(r => r.Repeated) < 8 || hits.Count(r => r.First) < 4 || hits.Count(r => !r.First) < 4
            || hits.Select(r => r.Words[0]).Distinct().Count() < 8
            || hits.Select(r => (r.Words[0], r.Words[1], r.Words[2])).Distinct().Count() < 12
            || hits.Select(r => clause ? new string(Controls.Replace(r.Target, " ")
                .Where(c => c is >= '\u3400' and <= '\u9fff').ToArray()) : r.Target).Distinct().Count() < 12)
            return false;
        var pairs = new Dictionary<(string, string), int>();
        foreach (var hit in hits)
        {
            var seen = new HashSet<(string, string)>();
            for (int i = 1; i < hit.Words.Length; i++)
            {
                var pair = (hit.Words[i - 1], hit.Words[i]);
                if (!seen.Add(pair)) continue;
                int votes = pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
                if (clause ? votes * 3 > hits.Count : votes * 2 >= hits.Count) return false;
            }
        }
        return true;
    }

    // Count complete Han runs, never sliding windows from a name or longer phrase.
    // Build a chapter index only for clauses repeated twice on at least eight rows.
    private static void IncludeRepeatedClauses(IReadOnlyList<(string Source, string Target)> lines,
        HashSet<string> result)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void CountRuns(string target)
        {
            counts.Clear();
            var visible = Controls.Replace(target, " ");
            foreach (var match in HanRun.EnumerateMatches(visible))
            {
                if (match.Length is < 8 or > 40) continue;
                var phrase = visible.Substring(match.Index, match.Length);
                counts[phrase] = counts.GetValueOrDefault(phrase) + 1;
            }
        }

        var support = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (source, target) in lines)
        {
            if (source is not { Length: >= 18 and <= 4096 } || target is not { Length: >= 17 and <= 8192 }) continue;
            CountRuns(target);
            foreach (var (phrase, count) in counts)
                if (count >= 2 && phrase.Distinct().Count() >= 6 && phrase.Intersect(SentenceMarkers).Count() >= 3)
                    support[phrase] = support.GetValueOrDefault(phrase) + 1;
        }
        var groups = support.Where(p => p.Value >= 8).ToDictionary(p => p.Key,
            _ => new Dictionary<string, Evidence>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (groups.Count == 0) return;
        foreach (var (source, target) in lines)
        {
            if (source is not { Length: >= 18 and <= 4096 } || target is not { Length: >= 8 and <= 8192 }) continue;
            CountRuns(target);
            if (!counts.Keys.Any(groups.ContainsKey) || SourceWords(source) is not { } words) continue;
            var key = string.Join(' ', words);
            var text = target.Trim();
            foreach (var (phrase, count) in counts)
                if (groups.TryGetValue(phrase, out var bucket))
                    bucket.TryAdd(key, new(source, words, text, text.StartsWith(phrase, StringComparison.Ordinal), count >= 2));
        }
        foreach (var bucket in groups.Values)
        {
            if (bucket.Count < 20 || !Diverse(bucket.Values, clause: true)) continue;
            foreach (var row in bucket.Values)
            {
                if (!row.Repeated || result.Contains(row.Source)) continue;
                var visible = Controls.Replace(row.Target, " ");
                int letters = row.Words.Sum(w => w.Length);
                if (ClauseEnds.Count(visible) > Math.Max(1, ClauseEnds.Count(Controls.Replace(row.Source, " ")))
                    || letters >= 45 && visible.Count(c => c is >= '\u3400' and <= '\u9fff') * 5 >= letters * 4)
                    result.Add(row.Source);
            }
        }
    }

    private static int Balance(string value)
    {
        var plain = Controls.Replace(value, " ");
        int balance = 0;
        foreach (char c in plain)
            balance += c switch { '(' or '（' => 1, ')' or '）' => -1, _ => 0 };
        return balance;
    }

    // A short line cannot establish repetition on its own. Only extend a
    // confirmed run when many of its independent witnesses ALSO gained a
    // closing parenthesis. Newly included rows never become witnesses.
    private static void IncludeDamagedNeighbors(IReadOnlyList<(string Source, string Target)> lines,
        ILookup<string, int> positions, HashSet<string> witnesses, string sentence, HashSet<string> result)
    {
        var nearby = new HashSet<int>();
        foreach (string witness in witnesses)
            foreach (int pos in positions[witness])
                for (int i = Math.Max(0, pos - 6); i <= Math.Min(lines.Count - 1, pos + 6); ++i)
                    nearby.Add(i);
        foreach (int n in nearby)
        {
            var (source, target) = lines[n];
            if (source is not { Length: > 0 and <= 4096 } || target is not { Length: > 0 and <= 8192 }
                || result.Contains(source) || !target.Contains(sentence, StringComparison.Ordinal)
                || Balance(source) != 0 || Balance(target) >= 0) continue;
            var plain = Controls.Replace(source, " ");
            // An English sentence may include a name or loanword such as café.
            // Do not broaden the evidence used to establish the repeated phrase.
            int ascii = plain.Count(char.IsAsciiLetter);
            if (ascii == 0 || plain.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c)
                    && (ascii < 12 || c is < '\u00c0' or > '\u00ff'))
                || plain.Count(c => char.IsLetter(c) && !char.IsAsciiLetter(c)) > 1
                || !Controls.Replace(target, " ").Contains(sentence, StringComparison.Ordinal)) continue;
            string? previous = null;
            for (int j = Math.Max(0,n-6); j <= Math.Min(lines.Count-1,n+6); j++)
            {
                var other = lines[j].Source;
                if (!witnesses.Contains(other)) continue;
                if (previous != null && previous != other) { result.Add(source); break; }
                previous = other;
            }
        }
    }
}
