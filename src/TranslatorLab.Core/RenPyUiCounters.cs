using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Only recognizable display layouts may contain anonymous Python fields.
// A bare field, a key or an empty Ren'Py tag is not evidence of a layout.
internal static class RenPyUiCounters
{
    private const string Label = @"[A-Z][a-zA-Z]+(?: [A-Za-z]+)*";
    private const string Column = Label + @":? \$?\{\}";
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Layout = new(
        @"\A(?:" + Label + @"(?::? \{\} / (?:\{\}|[0-9]+)| (?:\+?\$|#)\{\}|: \{\} \([a-zA-Z]+(?: [a-zA-Z]+)*\)| \([A-Z][a-z]+ \{\}, [a-z]+\))"
        + "|" + Column + "(?: · " + Column + @"){1,2}"
        + @"|\{\}  \{\} \+ \{\}  " + Label + @" \{\})\z", Options);
    private static readonly Regex Words = new(@"[A-Za-z]+(?: [A-Za-z]+)*", Options);

    internal static bool IsLayout(string text) =>
        text.Length is >= 6 and <= 160 && text.Contains("{}", StringComparison.Ordinal)
        && !CommonGameUiTranslations.NumberedUiLabels.ContainsKey(text) && Layout.IsMatch(text);

    // Manual corrections also round-trip the localized value by itself.
    // Accept the same display structures only. The original English pair
    // still has to pass Matches, including the exact count and denominator.
    private static readonly Regex Localized = new(
        @"\A(?:L:?\{\}/(?:\{\}|[0-9]+)|L(?:\+?\$|#)\{\}|L:\{\}\(L\)|L\(L\{\},L\)"
        + @"|L:?\$?\{\}(?:·L:?\$?\{\}){1,2}|\{\}\{\}\+\{\}L\{\})\z", Options);

    internal static bool IsLocalizedLayout(string text) =>
        text.Length <= 512 && text.AsSpan().ContainsAnyInRange('\u3400','\u9fff')
        && Shape(text) is { } shape && Localized.IsMatch(shape);

    // In grouped Chinese UI translation keep the layout local. Translating
    // columns separately also avoids asking the model to infer a currency or
    // parenthesis from an opaque marker. Never commit a partial result.
    internal static Func<IReadOnlyList<string>, string?> Plan(string source, ProtectedText masked,
        Action<string> enqueue, int offset, bool traditional)
    {
        var parts = new List<(string Text, int Index, bool Tip)>();
        using var tokens = masked.Tokens.Keys.GetEnumerator();
        int start = 0;
        // Preserve one token per field for corrections, imported translations
        // and authoring. Only the grouped worker sees the labels in isolation.
        void Literal(int end)
        {
            var literal = new StringBuilder();
            while (start < end)
            {
                int field = source.IndexOf("{}", start, end - start, StringComparison.Ordinal);
                if (field < 0) { literal.Append(source.AsSpan(start, end - start)); break; }
                if (!tokens.MoveNext()) throw new InvalidDataException();
                // The general protector includes the currency in a $-field.
                var token = masked.Tokens[tokens.Current];
                int left = field + 2 - token.Length;
                if (left < start || !source.AsSpan(left, token.Length).SequenceEqual(token))
                    throw new InvalidDataException();
                literal.Append(source.AsSpan(start, left - start)).Append(tokens.Current);
                start = field + 2;
            }
            parts.Add((literal.ToString(), -1, false));
        }
        foreach (var match in Words.EnumerateMatches(source))
        {
            if (match.Index > start) Literal(match.Index);
            start = match.Index + match.Length;
            var label = source.Substring(match.Index, match.Length);
            var tail = source.AsSpan(start);
            bool amount = tail.StartsWith(" $") || tail.StartsWith(" +$") || tail.StartsWith(": $");
            bool tip = amount && (label.Equals("Tip", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Tips", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith("Tip ", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith("Tips ", StringComparison.OrdinalIgnoreCase));
            int index = offset++;
            enqueue(label);
            parts.Add((label, index, tip));
        }
        if (start < source.Length) Literal(source.Length);
        if (tokens.MoveNext()) throw new InvalidDataException();
        return values =>
        {
            var result = new StringBuilder();
            foreach (var (label, index, tip) in parts)
            {
                if (index < 0) { result.Append(label); continue; }
                var value = values[index]?.Trim(' ');
                if (string.IsNullOrEmpty(value) || value.Length > 160
                    || !value.All(c => char.IsLetter(c) || c == ' ')
                    || !value.Any(c => c is >= '\u3400' and <= '\u9fff')) return null;
                if (tip) value = value.Replace("提示", traditional ? "小費" : "小费", StringComparison.Ordinal);
                if (label == "Day" && source.Contains("(Day {}", StringComparison.Ordinal)) value = "日期";
                if (label == "Tied" && source.EndsWith(" #{}", StringComparison.Ordinal)) value = traditional ? "並列" : "并列";
                result.Append(value);
            }
            return result.ToString();
        };
    }

    internal static bool Matches(string source, string translation)
        => translation.Length is > 0 and <= 512 && Shape(source) is { } shape && shape == Shape(translation);

    private static string? Shape(string text)
    {
        var result = new StringBuilder();
        bool inLabel = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ' ')
            {
                // Ignore spacing around labels but not inside a field or number.
                if (i > 0 && (text[i-1] is '{' or '$' or '#' or >= '0' and <= '9'
                    || text[i-1] == '+' && text.AsSpan(i).TrimStart(' ').StartsWith("$")))
                    return null;
                continue;
            }
            if (char.IsLetter(c))
            {
                if (!inLabel) result.Append('L');
                inLabel = true;
                continue;
            }
            inLabel = false;
            char mark = c switch { '（' => '(', '）' => ')', '，' => ',', '：' => ':', _ => c };
            if (!char.IsAsciiDigit(mark) && !"{}():,+$#·/".Contains(mark)) return null;
            result.Append(mark);
        }
        return result.ToString();
    }
}
