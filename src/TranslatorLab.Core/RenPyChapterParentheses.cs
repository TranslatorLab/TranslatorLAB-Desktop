using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class RenPyChapterParentheses
{
    private static readonly Regex Words = new(@"\b[A-Za-z]{2,}(?:['-][A-Za-z]+)*\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // A complete source aside and a single surviving edge of the draft must
    // agree on the sentence ending. Never rebalance punctuation inside prose.
    internal static string Review(string source, string value)
    {
        if (source.Length is < 8 or > 300 || source[0] != '(' || source[^1] != ')'
            || value.Length is < 5 or > 600) return value;
        bool left = value[0] is '(' or '（', right = value[^1] is ')' or '）';
        if (left == right) return value;

        var english = source.AsSpan(1, source.Length - 2);
        var chinese = left ? value.AsSpan(1) : value.AsSpan(0, value.Length - 1);
        if (!char.IsAsciiLetterUpper(english[0]) || !Han(chinese[0])) return value;
        if (english.EndsWith("..."))
        {
            if (!chinese.EndsWith("……") || !char.IsAsciiLetter(english[^4]) || !Han(chinese[^3])) return value;
        }
        else if ((english[^1], chinese[^1]) is not (('.', '。') or ('?', '？') or ('!', '！'))
            || !char.IsAsciiLetter(english[^2]) || !Han(chinese[^2])) return value;

        // This also excludes nested or stray brackets, markup and mixed scripts.
        foreach (char c in english)
            if (!char.IsAsciiLetter(c) && c is not (' ' or ',' or '.' or '?' or '!' or '\'' or '-')) return value;
        int count = 0;
        foreach (char c in chinese)
            if (Han(c)) count++;
            else if (c is not ('。' or '！' or '？' or '，' or '、' or '…' or '—')) return value;
        if (count < 3 || Words.Count(english) < 2) return value;

        return left ? value + (value[0] == '(' ? ")" : "）") : (value[^1] == ')' ? "(" : "（") + value;
    }

    private static bool Han(char c) => c is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff';
}
