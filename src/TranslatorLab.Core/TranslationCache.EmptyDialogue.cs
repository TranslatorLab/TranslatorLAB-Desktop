using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    private static readonly Regex DashOrLyricTopic = DraftPattern(
        @"\b(?:dash(?:es)?|hyphens?|minus|dotted|dots?|ellips(?:is|es)|spacing|separator|morse|" +
        @"lyrics?|songs?|sing(?:ing)?|chorus|music|rhythm|melody|refrain)\b");

    // An intact English sentence can collapse to a wire separator. Leave
    // short replies, ellipses, names, markup and authored dashes alone.
    internal static bool IsEmptyDialogueDraft(string sourceLanguage, string targetLanguage,
        string kind, string source, string translation)
    {
        if (kind != "dialogue" || sourceLanguage is not ("en" or "auto")
            || targetLanguage is not ("zh-CN" or "zh-TW")) return false;
        var value = translation.AsSpan().Trim();
        if (value.Length < 3 || value.IndexOfAnyExcept("-–—－") >= 0) return false;

        var text = source.Trim();
        if (text.Length is < 20 or > 1200 || !char.IsAsciiLetterUpper(text[0])
            || text[^1] is not ('.' or '!' or '?') || KeyInstruction.IsMatch(text)
            || ParenthesisTopic.IsMatch(text) || DashOrLyricTopic.IsMatch(text)) return false;

        int letters = 0;
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsAsciiLetter(c)) letters++;
            else if (c is '\'' or '’')
            {
                // The first and last characters are already constrained above.
                if (!char.IsAsciiLetter(text[i-1]) || !char.IsAsciiLetter(text[i+1])) return false;
            }
            else if (c is not (' ' or '.' or ',' or '?' or '!' or '…')) return false;
        }
        if (letters < 16) return false;
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ExtraTurnWords.Matches(text))
        {
            string word = match.Value;
            if (word.AsSpan(1).ContainsAnyInRange('A','Z')) return false;
            if (char.IsAsciiLetterUpper(word[0]) && match.Index > 0 && word != "I"
                && !word.StartsWith("I'",StringComparison.Ordinal) && !word.StartsWith("I’",StringComparison.Ordinal))
            {
                var prefix = text.AsSpan(0,match.Index).TrimEnd();
                if (prefix[^1] is not ('.' or '?' or '!' or '…')) return false;
            }
            words.Add(word);
        }
        return words.Count >= 5 && words.Overlaps(ExtraTurnGrammar);
    }
}
