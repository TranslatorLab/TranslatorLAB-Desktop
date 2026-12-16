using System.Text;

namespace EnCn.LiveTranslator.App;

internal sealed record ProtectedText(
    string Text,
    IReadOnlyDictionary<string, string> Tokens,
    string PlaceholderPrefix = "__RPT_",
    bool RpgMakerSyntax = false,
    bool RenPySyntax = false);

internal static class RenPyTextProtector
{
    private const string DefaultPlaceholderPrefix = "__RPT_";
    private static readonly string[] MenuControlTokens =
        [" (F)", " (R)", " (S)", " (B)", " (I)", " (disabled)"];

    public static ProtectedText Protect(string source, bool rpgMakerSyntax = false, bool renPySyntax = false)
    {
        var placeholderPrefix = SelectPlaceholderPrefix(source);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        var builder = new StringBuilder(source.Length);

        void AddToken(string value)
        {
            var placeholder = $"{placeholderPrefix}{tokens.Count:D4}__";
            tokens.Add(placeholder, value);
            builder.Append(placeholder);
        }

        void AppendSegment(string segment, bool allowNameBox)
        {
            for (var index = 0; index < segment.Length;)
            {
                if (rpgMakerSyntax && allowNameBox
                    && RpgMakerTextSyntax.TryReadNameBox(segment, index, out var box))
                {
                    var body = segment.Substring(index + box.PrefixLength, box.BodyLength);
                    if (RpgMakerTextSyntax.HasVisibleName(body))
                    {
                        AddToken(segment.Substring(index, box.PrefixLength));
                        AppendSegment(body, allowNameBox: false);
                        AddToken(">");
                    }
                    else AddToken(segment.Substring(index, box.Length));
                    index += box.Length;
                    continue;
                }
                var tokenLength = rpgMakerSyntax ? RpgMakerTextSyntax.FontCodeLength(segment, index) : 0;
                if (tokenLength == 0) tokenLength = ReadTokenLength(segment, index);
                if (tokenLength <= 0)
                {
                    builder.Append(segment[index++]);
                    continue;
                }
                AddToken(segment.Substring(index, tokenLength));
                index += tokenLength;
            }
        }
        AppendSegment(source, allowNameBox: true);
        return new ProtectedText(builder.ToString(), tokens, placeholderPrefix, rpgMakerSyntax, renPySyntax);
    }

    public static string? Restore(string translated, ProtectedText protectedText)
    {
        var restored = RestoreCore(translated, protectedText.Tokens, protectedText.PlaceholderPrefix);
        if (restored is not null && protectedText.RenPySyntax)
        {
            var source = RestoreCore(protectedText.Text, protectedText.Tokens, protectedText.PlaceholderPrefix);
            if (source is null || !HasSameRenPyInterpolations(source, restored)) return null;
        }
        // Name contents may be translated, but a generated '>' or a new escape
        // must not move the visible label outside its original control frame.
        if (restored is not null && protectedText.RpgMakerSyntax
            && (!HasValidNameBoxBoundaries(translated, protectedText)
                || !Protect(restored, rpgMakerSyntax: true).Tokens.Values.SequenceEqual(protectedText.Tokens.Values)))
            return null;
        return restored;
    }

    // Ren'Py evaluates unescaped square brackets as Python expressions. Private
    // placeholder fidelity alone does not exclude an additional raw expression
    // invented by the provider. Keep this opt-in: browser and other engine prose
    // may legitimately introduce visible square brackets.
    internal static bool HasSameRenPyInterpolations(string source, string translation)
    {
        static bool Collect(string text, out Dictionary<string, int> expressions)
        {
            expressions = new(StringComparer.Ordinal);
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] != '[') continue;
                if (index + 1 < text.Length && text[index + 1] == '[') { index++; continue; }
                var length = ReadRenPyInterpolationLength(text, index);
                if (length <= 0) return false;
                var expression = text.Substring(index, length);
                expressions[expression] = expressions.GetValueOrDefault(expression) + 1;
                index += length - 1;
            }
            return true;
        }

        // Manual native entries may reorder variables without changing the set
        // of expressions. Provider output still has the stricter placeholder
        // order check in RestoreCore.
        return Collect(source, out var expected) && Collect(translation, out var actual)
            && expected.Count == actual.Count
            && expected.All(pair => actual.TryGetValue(pair.Key, out var count) && count == pair.Value);
    }

    private static int ReadRenPyInterpolationLength(string text, int start)
    {
        var brackets = 1;
        var parentheses = 0;
        var braces = 0;
        var quote = '\0';
        var quoteLength = 0;
        var suffix = false;
        for (var index = start + 1; index < text.Length; index++)
        {
            var character = text[index];
            if (character is '\r' or '\n') return 0;
            if (quote != '\0')
            {
                if (character == '\\') { index++; continue; }
                if (character != quote) continue;
                if (quoteLength == 3)
                {
                    if (index + 2 >= text.Length || text[index + 1] != quote || text[index + 2] != quote) continue;
                    index += 2;
                }
                quote = '\0';
                continue;
            }
            // Ren'Py conversions / format suffixes end at their first ']';
            // quotes in the format specification are literal characters.
            if (suffix)
            {
                if (character == ']') return index - start + 1;
                continue;
            }
            if (character is '\'' or '"')
            {
                quote = character;
                quoteLength = index + 2 < text.Length && text[index + 1] == quote && text[index + 2] == quote ? 3 : 1;
                if (quoteLength == 3) index += 2;
                continue;
            }
            if (character == '(') { parentheses++; continue; }
            if (character == ')') { if (parentheses == 0) return 0; parentheses--; continue; }
            if (character == '{') { braces++; continue; }
            if (character == '}') { if (braces == 0) return 0; braces--; continue; }
            if (character == '[') { brackets++; continue; }
            if (character == ']')
            {
                if (--brackets == 0) return parentheses == 0 && braces == 0 ? index - start + 1 : 0;
                continue;
            }
            if (brackets == 1 && parentheses == 0 && braces == 0
                && (character == ':' || character == '!' && (index + 1 >= text.Length || text[index + 1] != '=')))
                suffix = true;
        }
        return 0;
    }

    private static bool HasValidNameBoxBoundaries(string translated, ProtectedText protectedText)
    {
        string? openingPlaceholder = null;
        foreach (var token in protectedText.Tokens.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // Only Protect's separated name-frame tokens match this shape;
            // opaque variable-only boxes and resource tags do not.
            if (openingPlaceholder is null
                && RpgMakerTextSyntax.TryReadNameBox(token.Value + "x>", 0, out var box)
                && box.PrefixLength == token.Value.Length && box.BodyLength == 1)
            {
                openingPlaceholder = token.Key;
                continue;
            }
            if (openingPlaceholder is null || token.Value != ">") continue;
            var opening = translated.IndexOf(openingPlaceholder, StringComparison.Ordinal);
            var closing = translated.IndexOf(token.Key, StringComparison.Ordinal);
            if (opening < 0 || closing < opening + openingPlaceholder.Length) return false;
            var bodyStart = opening + openingPlaceholder.Length;
            // Compare the still-protected body, before restoration can make an
            // invented '>' look like the legitimate closer and leave a spare
            // '>' outside the frame. Original inner variables remain tokens.
            if (translated.AsSpan(bodyStart, closing - bodyStart).IndexOfAny('<', '>') >= 0) return false;
            openingPlaceholder = null;
        }
        return openingPlaceholder is null;
    }

    // Retain the original overload for compatibility. New code passes the
    // ProtectedText value so even an empty token set keeps its private prefix.
    public static string? Restore(
        string translated,
        IReadOnlyDictionary<string, string> tokens) =>
        RestoreCore(translated, tokens, InferPlaceholderPrefix(tokens));

    private static string? RestoreCore(
        string translated,
        IReadOnlyDictionary<string, string> tokens,
        string placeholderPrefix)
    {
        if (string.IsNullOrWhiteSpace(translated))
        {
            return null;
        }

        var orderedTokens = tokens.OrderBy(
            static token => token.Key,
            StringComparer.Ordinal).ToArray();
        var previousPosition = -1;
        foreach (var token in orderedTokens)
        {
            if (CountOccurrences(translated, token.Key) != 1)
            {
                return null;
            }

            var position = translated.IndexOf(token.Key, StringComparison.Ordinal);
            if (position <= previousPosition)
            {
                return null;
            }

            previousPosition = position;
        }

        // The prefix never occurs in the source. Any unrecognized placeholder
        // in that private namespace was therefore invented by the model.
        var offset = 0;
        while ((offset = translated.IndexOf(
                   placeholderPrefix,
                   offset,
                   StringComparison.Ordinal)) >= 0)
        {
            var placeholderLength = ReadPlaceholderLength(
                translated,
                offset,
                placeholderPrefix);
            if (placeholderLength == 0)
            {
                // The namespace was absent from the source, so a malformed
                // occurrence can only be invented or damaged model output.
                return null;
            }

            var placeholder = translated.Substring(offset, placeholderLength);
            if (!tokens.ContainsKey(placeholder))
            {
                return null;
            }

            offset += placeholderLength;
        }

        foreach (var token in orderedTokens)
        {
            translated = translated.Replace(token.Key, token.Value, StringComparison.Ordinal);
        }

        return translated;
    }

    private static int ReadTokenLength(string source, int index)
    {
        foreach (var token in MenuControlTokens)
        {
            if (index + token.Length <= source.Length
                && string.CompareOrdinal(source, index, token, 0, token.Length) == 0)
            {
                return token.Length;
            }
        }

        if (source[index] == '$'
            && index + 1 < source.Length
            && source[index + 1] == '{')
        {
            var expressionLength = ReadBalancedLength(source, index + 1, '{', '}');
            return expressionLength > 0 ? expressionLength + 1 : 0;
        }

        if (source[index] == '\\')
        {
            return ReadRpgMakerEscapeLength(source, index);
        }

        if (index + 1 < source.Length
            && ((source[index] == '[' && source[index + 1] == '[')
                || (source[index] == '{' && source[index + 1] == '{')))
        {
            return 2;
        }

        return source[index] switch
        {
            '[' => ReadBalancedLength(source, index, '[', ']'),
            '{' => ReadBalancedLength(source, index, '{', '}'),
            '<' => ReadAngleTagLength(source, index),
            '%' => ReadPercentFormatLength(source, index),
            _ => 0,
        };
    }

    private static int ReadRpgMakerEscapeLength(string source, int start)
    {
        if (start + 1 >= source.Length)
        {
            return 0;
        }

        var next = source[start + 1];
        if (next == '\\' || next is '$' or '.' or '|' or '!' or '>' or '<' or '^' or '{' or '}')
        {
            return 2;
        }

        if (!char.IsAsciiLetter(next))
        {
            return 0;
        }

        var cursor = start + 2;
        while (cursor < source.Length && char.IsAsciiLetter(source[cursor]))
        {
            cursor++;
        }

        if (cursor < source.Length && source[cursor] == '[')
        {
            var argumentLength = ReadBalancedLength(source, cursor, '[', ']');
            return argumentLength > 0 ? cursor - start + argumentLength : cursor - start;
        }

        if (cursor < source.Length && source[cursor] == '<')
        {
            var argumentLength = ReadAngleTagLength(source, cursor);
            return argumentLength > 0 ? cursor - start + argumentLength : cursor - start;
        }

        return cursor - start;
    }

    private static int ReadBalancedLength(
        string source,
        int start,
        char opening,
        char closing)
    {
        var depth = 0;
        var quote = '\0';
        var escaped = false;
        for (var index = start; index < source.Length; index++)
        {
            var current = source[index];
            if (current is '\r' or '\n')
            {
                return 0;
            }

            if (quote != '\0')
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (current is '\'' or '"')
            {
                quote = current;
                continue;
            }

            if (current == opening)
            {
                depth++;
            }
            else if (current == closing)
            {
                depth--;
                if (depth == 0)
                {
                    return index - start + 1;
                }
            }
        }

        return 0;
    }

    private static int ReadAngleTagLength(string source, int start)
    {
        var quote = '\0';
        var escaped = false;
        for (var index = start + 1; index < source.Length; index++)
        {
            var current = source[index];
            if (current is '\r' or '\n' or '<')
            {
                return 0;
            }

            if (quote != '\0')
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (current is '\'' or '"')
            {
                quote = current;
            }
            else if (current == '>')
            {
                return index - start + 1;
            }
        }

        return 0;
    }

    private static int ReadPercentFormatLength(string source, int start)
    {
        if (start + 1 >= source.Length)
        {
            return 0;
        }

        if (source[start + 1] == '%')
        {
            return 2;
        }

        var cursor = start + 1;
        if (source[cursor] == '(')
        {
            cursor++;
            var keyStart = cursor;
            while (cursor < source.Length
                   && source[cursor] != ')'
                   && source[cursor] is not '\r' and not '\n')
            {
                cursor++;
            }

            if (cursor == keyStart || cursor >= source.Length || source[cursor] != ')')
            {
                return 0;
            }

            cursor++;
        }

        while (cursor < source.Length && source[cursor] is '#' or '0' or '-' or '+')
        {
            cursor++;
        }

        while (cursor < source.Length && char.IsDigit(source[cursor]))
        {
            cursor++;
        }

        // RPG Maker plugins commonly use positional tokens such as %1 and
        // %2 without a printf type suffix.
        if (cursor > start + 1
            && (cursor >= source.Length
                || source[cursor] is not ('.' or 'h' or 'l' or 'L'
                    or 'd' or 'i' or 'o' or 'u' or 'x' or 'X'
                    or 'e' or 'E' or 'f' or 'F' or 'g' or 'G' or 'c' or 'r' or 's' or 'a')))
        {
            return cursor - start;
        }

        if (cursor < source.Length && source[cursor] == '.')
        {
            cursor++;
            var precisionStart = cursor;
            while (cursor < source.Length && char.IsDigit(source[cursor]))
            {
                cursor++;
            }

            if (cursor == precisionStart)
            {
                return 0;
            }
        }

        if (cursor < source.Length && source[cursor] is 'h' or 'l' or 'L')
        {
            cursor++;
        }

        if (cursor >= source.Length
            || source[cursor] is not ('d' or 'i' or 'o' or 'u' or 'x' or 'X'
                or 'e' or 'E' or 'f' or 'F' or 'g' or 'G' or 'c' or 'r' or 's' or 'a'))
        {
            return 0;
        }

        return cursor - start + 1;
    }

    private static string SelectPlaceholderPrefix(string source)
    {
        if (!source.Contains(DefaultPlaceholderPrefix, StringComparison.Ordinal))
        {
            return DefaultPlaceholderPrefix;
        }

        for (var suffix = 1; ; suffix++)
        {
            var candidate = $"__RPT{suffix}_";
            if (!source.Contains(candidate, StringComparison.Ordinal))
            {
                return candidate;
            }
        }
    }

    private static string InferPlaceholderPrefix(IReadOnlyDictionary<string, string> tokens)
    {
        var placeholder = tokens.Keys.FirstOrDefault();
        if (placeholder is null)
        {
            return DefaultPlaceholderPrefix;
        }

        var suffixStart = placeholder.LastIndexOf('_', placeholder.Length - 3);
        return suffixStart >= 0
            ? placeholder[..(suffixStart + 1)]
            : DefaultPlaceholderPrefix;
    }

    private static int ReadPlaceholderLength(
        string text,
        int start,
        string prefix)
    {
        var cursor = start + prefix.Length;
        var digitStart = cursor;
        while (cursor < text.Length && char.IsDigit(text[cursor]))
        {
            cursor++;
        }

        return cursor > digitStart
               && cursor + 1 < text.Length
               && text[cursor] == '_'
               && text[cursor + 1] == '_'
            ? cursor - start + 2
            : 0;
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = text.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }
}
