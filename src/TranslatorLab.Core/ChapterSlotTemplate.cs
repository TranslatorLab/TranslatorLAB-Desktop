using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// The caller scopes a key to a chapter, kind and language pair. This class
// only identifies the same literal sentence with different Ren'Py slots.
internal sealed class ChapterSlotTemplate
{
    private static readonly Regex Placeholder = new(@"__RPT_[0-9]{4}__", RegexOptions.CultureInvariant);
    private static readonly Regex Variable = new(@"\A\[[A-Za-z][A-Za-z_]{0,63}\]\z", RegexOptions.CultureInvariant);
    private static readonly Regex Color = new(@"\A\{color=#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\}\z");
    private static readonly Regex Size = new(@"\A\{size=[+-]?[1-9][0-9]{0,2}\}\z");
    private static readonly Regex SpecialField = new(
        @"(?:^|_)(?:if|elif|else|while|for|and|or|not|in|is|has|true|false|none|null|renpy|persistent|flag|condition|" +
        @"as|assert|async|await|break|class|continue|def|del|except|finally|from|global|import|lambda|nonlocal|pass|raise|return|try|with|yield|" +
        @"index|slot|id|pos|position|number|num|count|amount|quantity|price|score|level|money|points|time|age|gender|pronoun)(?:_|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Statement = new(
        @"^\s*(?:if|elif|else|while|for|def|return|jump|call|label|screen|python|default|define|import)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ProtectedText _source;
    internal string Key { get; }

    private ChapterSlotTemplate(ProtectedText source, string key)
    {
        _source = source;
        Key = key;
    }

    private static bool SafeLiteral(string literal) =>
        literal.AsSpan().IndexOfAny("[]{}［］【】⟦⟧<>\\%$=|_\u2028\u2029") < 0 &&
        !literal.Any(char.IsControl) && !literal.Contains("ZXV", StringComparison.OrdinalIgnoreCase);

    internal static ChapterSlotTemplate? Create(ProtectedText text)
    {
        if (!text.RenPySyntax || text.RpgMakerSyntax || text.RpgNarration ||
            text.PlaceholderPrefix != "__RPT_" || text.Tokens.Count is < 1 or > 32 ||
            text.Text.Length > 8192) return null;

        var literal = Placeholder.Replace(text.Text, "");
        if (!SafeLiteral(literal) || literal.Count(char.IsLetter) < 4 || Statement.IsMatch(literal)) return null;

        // Placeholder numbers identify occurrences. Add the distinct-variable
        // pattern as well, so (a,b,a) can never bind to (c,c,d) or (c,d,e).
        var key = new StringBuilder(text.Text).Append('\0');
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var formats = new Stack<char>();
        int cursor = 0;
        for (int i = 0; i < text.Tokens.Count; i++)
        {
            var marker = FormattableString.Invariant($"__RPT_{i:D4}__");
            if (!text.Tokens.TryGetValue(marker, out var token)) return null;
            int start = text.Text.IndexOf(marker, cursor, StringComparison.Ordinal);
            if (start < 0) return null;
            int end = start + marker.Length;
            if (Variable.IsMatch(token))
            {
                if (SpecialField.IsMatch(token[1..^1]) || token.Contains("__", StringComparison.Ordinal) ||
                    start > 0 && char.IsAsciiLetterOrDigit(text.Text[start - 1]) ||
                    end < text.Text.Length && char.IsAsciiLetterOrDigit(text.Text[end])) return null;
                names.TryAdd(token, names.Count);
                key.Append('v').Append(names[token]).Append(';');
            }
            else if (Color.IsMatch(token) || Size.IsMatch(token))
            {
                formats.Push(token[1]);
                key.Append(token[1]);
            }
            else if (token is "{/color}" or "{/size}")
            {
                if (!formats.TryPop(out var open) || open != token[2]) return null;
                key.Append('/').Append(open);
            }
            else return null;
            cursor = end;
        }
        if (formats.Count != 0 || RenPyTextProtector.Restore(text.Text, text) is null) return null;
        return new ChapterSlotTemplate(text, key.ToString());
    }

    internal string? Bind(string restoredTranslation, ChapterSlotTemplate target)
    {
        if (!string.Equals(Key, target.Key, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(restoredTranslation) || restoredTranslation.Length > 16384) return null;

        // Protect uses a fresh numbered marker for every occurrence. Compare
        // their exact ordered values before substituting the target's tokens.
        // Replacing bracketed names in the raw string could cascade or match
        // an escaped literal, an expression, or part of an unrelated tag.
        var draft = RenPyTextProtector.Protect(restoredTranslation, renPySyntax: true);
        if (draft.PlaceholderPrefix != _source.PlaceholderPrefix || draft.Tokens.Count != _source.Tokens.Count)
            return null;
        foreach (var (marker, value) in _source.Tokens)
            if (!draft.Tokens.TryGetValue(marker, out var actual) || value != actual) return null;
        var literal = Placeholder.Replace(draft.Text, "");
        if (!SafeLiteral(literal) || !literal.Any(char.IsLetter)) return null;
        return RenPyTextProtector.Restore(draft.Text, target._source);
    }
}
