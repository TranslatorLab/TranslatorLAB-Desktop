namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    private static readonly System.Text.RegularExpressions.Regex DashSound = DraftPattern(
        @"\A(?:a+h+|o+h+|u+h+|e+h+|h+m+|m{2,}|h+u+h+|(?:ha|he|ho|hi){2,}|ha|ho|o{2,}h*|" +
        @"ugh+|ar+gh+|gr+r*|bam|bang|boom|beep|bop|pow|thud|crash|clang|sigh|gasp|sniff|cough|sob|shh+|zzz+)\z");

    // A single hyphen is often intentional. Only independent machine rows
    // from the same chapter may establish a collapse. Keep the original
    // cache keys, but count punctuation and case variants as one witness.
    internal static HashSet<string> DashDialogueCluster(IEnumerable<(string Source,string Target)> lines)
    {
        var hits = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var starts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int strong = 0;
        foreach (var (source,target) in lines)
        {
            if (!target.AsSpan().Trim().SequenceEqual("-")) continue;
            var text = source.Trim();
            if (text.Length is < 10 or > 1200 || text[^1] is not ('.' or '!' or '?')
                || !MissingProseEnglish(text) || DashOrLyricTopic.IsMatch(text)
                || text.AsSpan().IndexOfAny('-', '—', '–') >= 0 || text.Count(char.IsAsciiLetter) < 6) continue;

            var words = ExtraTurnWords.Matches(text).Select(m => m.Value.Replace('’','\'')).ToArray();
            if (words.Length < 2 || words.Length == 2 && char.IsAsciiLetterUpper(words[1][0])
                || words.Any(w => w.AsSpan(1).ContainsAnyInRange('A','Z') || DashSound.IsMatch(w))
                || words.Where(w => w.Length >= 2 && w.AsSpan().IndexOfAny("aeiouyAEIOUY") >= 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() < 2) continue;

            hits.Add(source);
            if (!seen.Add(string.Join(' ',words))) continue;
            starts.Add(words[0]);
            // Apply the existing prose standard without ever treating one
            // dash as evidence of a defective standalone translation.
            if (IsEmptyDialogueDraft("en","zh-CN","dialogue",text,"---")) strong++;
        }
        if (seen.Count < 8 || strong < 6 || starts.Count < 5) hits.Clear();
        return hits;
    }
}
