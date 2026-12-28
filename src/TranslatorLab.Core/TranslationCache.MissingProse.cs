using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    private static readonly Regex HeadingStyle = new(@"\A\{[ib]\}\{color=#[0-9a-fA-F]{6}\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ShortHanPhrase = DraftPattern(@"\A[\u3400-\u9fff]+(?:[,，][\u3400-\u9fff]+)?\z");

    // A short Chinese answer alone is not an error. Require either a
    // retained heading with a missing body, or substantial independent
    // sentences collapsed to one tiny phrase. Only used for machine drafts.
    internal static bool IsMissingProseDraft(string sourceLanguage, string targetLanguage,
        string kind, string source, string translation)
    {
        if (kind != "dialogue" || sourceLanguage is not ("auto" or "en")
            || targetLanguage is not ("zh-CN" or "zh-TW")) return false;
        string text = source.Trim();
        string value = translation.Trim();
        if (text.StartsWith('{')) return MissingHeadingBody(text,value);
        if (text.Length is < 100 or > 1200 || text[^1] is not ('.' or '?' or '!' or '…')
            || value.Length < 3) return false;
        value = value.Replace(" ","").Replace("　","");
        if (value.Length is < 3 or > 8) return false;
        if (value[^1] is '.' or '!' or '?' or '。' or '！' or '？' or '…') value = value[..^1];
        if (!ShortHanPhrase.IsMatch(value)) return false;
        int han = value.Count(c => c is >= '\u3400' and <= '\u9fff');
        if (han is < 3 or > 6 || !MissingProseEnglish(text)
            || text.Count(char.IsAsciiLetter) < Math.Max(80,18*han)) return false;

        int sentences = 0, clauses = 0, sentenceWords = 0, clauseWords = 0, previousEnd = 0;
        var words = ExtraTurnWords.Matches(text);
        if (words.Count < 18) return false;
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in words)
        {
            var gap = text.AsSpan(previousEnd,match.Index-previousEnd);
            if (gap.IndexOfAny(".!?…") >= 0) sentenceWords = 0;
            if (gap.IndexOfAny(",.!?…—–") >= 0) clauseWords = 0;
            string word = match.Value.Replace('’','\'');
            if (word.AsSpan(1).ContainsAnyInRange('A','Z')
                || sentenceWords != 0 && char.IsAsciiLetterUpper(word[0])
                    && word != "I" && !word.StartsWith("I'",StringComparison.Ordinal)) return false;
            distinct.Add(word);
            if (++sentenceWords == 3) sentences++;
            if (++clauseWords == 4) clauses++;
            previousEnd = match.Index + match.Length;
        }
        return sentences >= 2 && clauses >= 2 && distinct.Count >= 16
            && distinct.Count(ExtraTurnGrammar.Contains) >= 4
            && distinct.Count(w => w.Length >= 4 && !ExtraTurnGrammar.Contains(w)) >= 8;
    }

    private static bool MissingHeadingBody(string text,string value)
    {
        // Match only the authored double style with this exact closing
        // order. Moving the body inside the tags is intentionally ambiguous.
        if (text.Length > 1300 || value.Length > 64 || !value.StartsWith('{')) return false;
        var open = HeadingStyle.Match(text);
        if (!open.Success || !value.StartsWith(open.Value,StringComparison.Ordinal)) return false;
        var close = text[1]=='i' ? "{/i}{/color}" : "{/b}{/color}";
        int end = text.IndexOf(close,open.Length,StringComparison.Ordinal);
        if (end <= open.Length || !value.EndsWith(close,StringComparison.Ordinal)
            || value.Length <= open.Length + close.Length) return false;
        var label = value[open.Length..^close.Length];
        if (label[^1] is not (':' or '：') || !ShortHanPhrase.IsMatch(label[..^1])
            || label.Count(c => c is >= '\u3400' and <= '\u9fff') is < 2 or > 12) return false;

        var heading = text[open.Length..end].Trim();
        var body = text[(end+close.Length)..].Trim();
        if (heading.Length is < 2 or > 40 || !heading.EndsWith(':')
            || body.Length is < 24 or > 1200 || body[^1] is not ('.' or '?' or '!')
            || !MissingProseEnglish(heading[..^1].TrimEnd()) || !MissingProseEnglish(body)
            || heading.Count(char.IsAsciiLetter) < 8 || body.Count(char.IsAsciiLetter) < 16) return false;
        var titleWords = Unique(heading);
        var bodyWords = Unique(body);
        return titleWords.Count >= 2 && bodyWords.Count >= 4 && bodyWords.Overlaps(ExtraTurnGrammar);

        static HashSet<string> Unique(string part) => ExtraTurnWords.Matches(part)
            .Select(m => m.Value.Replace('’','\'')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool MissingProseEnglish(string text)
    {
        if (text.Length == 0 || !char.IsAsciiLetterUpper(text[0])) return false;
        for (int i=1; i<text.Length; i++)
        {
            char c = text[i];
            if (char.IsAsciiLetter(c)) continue;
            if (c is '\'' or '’')
            {
                if (!char.IsAsciiLetter(text[i-1]) || i+1==text.Length || !char.IsAsciiLetter(text[i+1])) return false;
            }
            else if (c == '.' && char.IsAsciiLetter(text[i-1]) && i+1<text.Length && char.IsAsciiLetter(text[i+1]))
                return false;
            else if (c is not (' ' or ',' or '.' or '?' or '!' or '…' or '-' or '—' or '–')) return false;
        }
        return !ExtraTurnTopic.IsMatch(text) && !ExtraTurnLabel.IsMatch(text)
            && !KeyInstruction.IsMatch(text) && !ParenthesisTopic.IsMatch(text);
    }
}
