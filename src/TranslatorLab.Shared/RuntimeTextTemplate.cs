#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace TranslatorLab.Shared;

/// <summary>
/// Builds numeric runtime templates and applies templates whose placeholders
/// capture arbitrary non-empty text. The template grammar uses {0}, {1}, ...
/// placeholders and {{ / }} for literal braces.
/// </summary>
internal static class RuntimeTextTemplate
{
    private const int MaximumPlaceholderIndex = 4095;

    public static bool TryCreate(string? actualText, out string template)
    {
        template = string.Empty;
        if (string.IsNullOrEmpty(actualText)
            || !TryGetNextPlaceholderIndex(actualText, out var placeholderIndex))
        {
            return false;
        }

        var builder = new StringBuilder(actualText.Length + 16);
        var addedPlaceholder = false;
        var index = 0;
        var noMoreTagEnds = false;
        while (index < actualText.Length)
        {
            if (actualText[index] == '[')
            {
                // Ren'Py's [[ escape displays a literal '['. Its following
                // digits remain visible values, unlike digits in [w2] or
                // [items[2]!q:02]. Keep generic [12] UI counters templatable.
                if (index + 1 < actualText.Length && actualText[index + 1] == '[')
                {
                    builder.Append("[[");
                    index += 2;
                    continue;
                }

                var interpolationLength = ReadInterpolationLength(actualText, index);
                if (interpolationLength < 0)
                {
                    // An incomplete expression has no safe numeric identity.
                    return false;
                }
                if (interpolationLength > 0)
                {
                    // Generic {n} placeholders inside an interpolation are
                    // expression text (for example a quoted dictionary key).
                    // Escape every brace rather than treating them as captures.
                    AppendLiteral(builder, actualText, index, interpolationLength);
                    index += interpolationLength;
                    continue;
                }
            }

            if (actualText[index] == '<' && !noMoreTagEnds)
            {
                var tagEnd = actualText.IndexOf('>', index + 1);
                if (tagEnd >= 0)
                {
                    AppendProtectedLiteral(
                        builder,
                        actualText,
                        index,
                        tagEnd - index + 1);
                    index = tagEnd + 1;
                    continue;
                }

                // There cannot be another complete tag in the remaining suffix.
                // Remember that fact so repeated literal '<' characters do not
                // rescan the same suffix and turn template creation quadratic.
                noMoreTagEnds = true;
            }

            // Runtime misses may already contain the normalized UI key. Do
            // not turn digits in a second pass over {{size=+40}} into slots.
            var escapedTagLength = ReadDoubledRenPyTag(actualText, index);
            if (escapedTagLength != 0)
            {
                builder.Append(actualText, index, escapedTagLength);
                index += escapedTagLength;
                continue;
            }
            if (TryAppendExistingTemplateToken(builder, actualText, ref index))
            {
                continue;
            }

            // Ren'Py tags carry numeric colours, sizes, timing and asset names.
            // Those numbers are syntax, not changing values in the displayed text.
            if (actualText[index] == '{' && index + 1 < actualText.Length
                && (char.IsLetter(actualText[index + 1]) || actualText[index + 1] is '/' or '=' or '#'))
            {
                var tagEnd = actualText.IndexOf('}', index + 1);
                if (tagEnd >= 0)
                {
                    AppendProtectedLiteral(builder, actualText, index, tagEnd - index + 1);
                    index = tagEnd + 1;
                    continue;
                }
            }

            if (IsAsciiDigit(actualText[index]))
            {
                while (index < actualText.Length && IsAsciiDigit(actualText[index]))
                {
                    index++;
                }

                if (placeholderIndex > MaximumPlaceholderIndex)
                {
                    return false;
                }

                builder.Append('{');
                builder.Append(placeholderIndex.ToString(CultureInfo.InvariantCulture));
                builder.Append('}');
                placeholderIndex++;
                addedPlaceholder = true;
                continue;
            }

            AppendLiteral(builder, actualText[index]);
            index++;
        }

        if (!addedPlaceholder)
        {
            return false;
        }

        template = builder.ToString();
        return true;
    }

    // UI templates double literal braces. A plain Ren'Py "{{" also escapes
    // prose, so require both closers and a known tag or translation identifier.
    internal static int ReadDoubledRenPyTag(string text, int start)
    {
        if (start + 4 >= text.Length || text[start] != '{' || text[start + 1] != '{') return 0;
        var body = start + 2;
        var end = body;
        while (end < text.Length && text[end] is not ('{' or '}' or '\r' or '\n')) end++;
        if (end == body || end + 1 >= text.Length || text[end] != '}' || text[end + 1] != '}') return 0;
        var length = end + 2 - start;
        if (text[body] == '#')
        {
            if (body + 1 == end) return 0;
            for (int i = body + 1; i < end; i++)
                if (!char.IsLetterOrDigit(text[i]) && text[i] is not ('_' or '-' or '.')) return 0;
            return length;
        }
        var equal = text.IndexOf('=', body, end - body);
        if (equal == end - 1) return 0;
        var name = text.Substring(body, (equal < 0 ? end : equal) - body);
        var valid = equal >= 0
            ? name is "color" or "size" or "alpha" or "font" or "outlinecolor" or "cps" or "k"
                or "a" or "image" or "alt" or "space" or "vspace" or "w" or "p" or "nw"
            : name is "b" or "i" or "u" or "s" or "plain" or "rb" or "rt" or "art" or "noalt"
                or "w" or "p" or "nw" or "fast" or "done" or "clear"
                or "/b" or "/i" or "/u" or "/s" or "/plain" or "/rb" or "/rt" or "/art" or "/noalt"
                or "/color" or "/size" or "/alpha" or "/font" or "/outlinecolor" or "/cps"
                or "/k" or "/a" or "/alt";
        return valid ? length : 0;
    }

    public static bool TryMatch(
        string? template,
        string? actualText,
        out string[] captures)
    {
        captures = [];
        if (template is null
            || actualText is null
            || !TryParseTemplate(template, out var parts, out var captureCount)
            || HasAdjacentPlaceholders(parts))
        {
            return false;
        }

        var captured = new string?[captureCount];
        var actualIndex = 0;
        for (var partIndex = 0; partIndex < parts.Count; partIndex++)
        {
            var part = parts[partIndex];
            if (!part.IsPlaceholder)
            {
                if (actualIndex > actualText.Length - part.Literal.Length
                    || string.CompareOrdinal(
                        actualText,
                        actualIndex,
                        part.Literal,
                        0,
                        part.Literal.Length) != 0)
                {
                    return false;
                }

                actualIndex += part.Literal.Length;
                continue;
            }

            var existing = captured[part.PlaceholderIndex];
            if (existing is not null)
            {
                if (actualIndex > actualText.Length - existing.Length
                    || string.CompareOrdinal(
                        actualText,
                        actualIndex,
                        existing,
                        0,
                        existing.Length) != 0)
                {
                    return false;
                }

                actualIndex += existing.Length;
                continue;
            }

            if (actualIndex >= actualText.Length)
            {
                return false;
            }

            var captureEnd = actualText.Length;
            var nextPartIndex = partIndex + 1;
            if (nextPartIndex < parts.Count)
            {
                var boundary = parts[nextPartIndex];
                if (boundary.IsPlaceholder)
                {
                    return false;
                }

                captureEnd = actualText.IndexOf(
                    boundary.Literal,
                    actualIndex + 1,
                    StringComparison.Ordinal);
                if (captureEnd < 0)
                {
                    return false;
                }
            }

            if (captureEnd == actualIndex)
            {
                return false;
            }

            captured[part.PlaceholderIndex] = actualText.Substring(
                actualIndex,
                captureEnd - actualIndex);
            actualIndex = captureEnd;
        }

        if (actualIndex != actualText.Length || captured.Any(value => value is null))
        {
            return false;
        }

        captures = captured.Select(value => value!).ToArray();
        return true;
    }

    public static bool TryRender(
        string? translatedTemplate,
        IReadOnlyList<string>? captures,
        out string result)
    {
        result = string.Empty;
        if (translatedTemplate is null
            || captures is null
            || !TryParseTemplate(
                translatedTemplate,
                out var parts,
                out var captureCount)
            || captureCount != captures.Count
            || HasAdjacentPlaceholders(parts)
            || captures.Any(string.IsNullOrEmpty))
        {
            return false;
        }

        var builder = new StringBuilder(translatedTemplate.Length + 16);
        foreach (var part in parts)
        {
            if (part.IsPlaceholder)
            {
                builder.Append(captures[part.PlaceholderIndex]);
            }
            else
            {
                builder.Append(part.Literal);
            }
        }

        result = builder.ToString();
        return true;
    }

    public static bool TryApply(
        string? sourceTemplate,
        string? translatedTemplate,
        string? actualText,
        out string result)
    {
        result = string.Empty;
        return TryMatch(sourceTemplate, actualText, out var captures)
               && TryRender(translatedTemplate, captures, out result);
    }

    // A stray closing brace makes a translated UI key unusable even when
    // every visible control and numbered slot is still present.
    internal static bool PreservesNumericTemplate(string source, string translation) =>
        !TryParseTemplate(source, out _, out var count) || count == 0
        || TryParseTemplate(translation, out _, out var translatedCount) && translatedCount == count;

    private static bool TryParseTemplate(
        string template,
        out IReadOnlyList<TemplatePart> parts,
        out int captureCount)
    {
        parts = [];
        captureCount = 0;
        var parsed = new List<TemplatePart>();
        var literal = new StringBuilder();
        var seen = new HashSet<int>();
        var highestPlaceholder = -1;
        var index = 0;
        while (index < template.Length)
        {
            var character = template[index];
            if (character == '{')
            {
                if (index + 1 < template.Length && template[index + 1] == '{')
                {
                    literal.Append('{');
                    index += 2;
                    continue;
                }

                FlushLiteral(parsed, literal);
                if (!TryReadPlaceholder(template, ref index, out var placeholderIndex))
                {
                    return false;
                }

                parsed.Add(TemplatePart.Placeholder(placeholderIndex));
                seen.Add(placeholderIndex);
                highestPlaceholder = Math.Max(highestPlaceholder, placeholderIndex);
                continue;
            }

            if (character == '}')
            {
                if (index + 1 >= template.Length || template[index + 1] != '}')
                {
                    return false;
                }

                literal.Append('}');
                index += 2;
                continue;
            }

            literal.Append(character);
            index++;
        }

        FlushLiteral(parsed, literal);
        captureCount = highestPlaceholder + 1;
        for (var expected = 0; expected < captureCount; expected++)
        {
            if (!seen.Contains(expected))
            {
                return false;
            }
        }

        parts = parsed;
        return true;
    }

    private static bool TryReadPlaceholder(
        string template,
        ref int index,
        out int placeholderIndex)
    {
        placeholderIndex = -1;
        var digitStart = index + 1;
        if (digitStart >= template.Length || !IsAsciiDigit(template[digitStart]))
        {
            return false;
        }

        if (template[digitStart] == '0'
            && digitStart + 1 < template.Length
            && IsAsciiDigit(template[digitStart + 1]))
        {
            return false;
        }

        var value = 0;
        var position = digitStart;
        while (position < template.Length && IsAsciiDigit(template[position]))
        {
            var digit = template[position] - '0';
            if (value > (MaximumPlaceholderIndex - digit) / 10)
            {
                return false;
            }

            value = (value * 10) + digit;
            position++;
        }

        if (position >= template.Length || template[position] != '}')
        {
            return false;
        }

        placeholderIndex = value;
        index = position + 1;
        return true;
    }

    private static bool HasAdjacentPlaceholders(IReadOnlyList<TemplatePart> parts)
    {
        for (var index = 1; index < parts.Count; index++)
        {
            if (parts[index - 1].IsPlaceholder && parts[index].IsPlaceholder)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetNextPlaceholderIndex(
        string value,
        out int nextPlaceholderIndex)
    {
        nextPlaceholderIndex = 0;
        var seen = new HashSet<int>();
        var highestPlaceholder = -1;
        var index = 0;
        while (index < value.Length)
        {
            if (value[index] == '[')
            {
                if (index + 1 < value.Length && value[index + 1] == '[')
                {
                    index += 2;
                    continue;
                }
                var interpolationLength = ReadInterpolationLength(value, index);
                if (interpolationLength < 0) return false;
                if (interpolationLength > 0)
                {
                    index += interpolationLength;
                    continue;
                }
            }

            if (index + 1 < value.Length
                && ((value[index] == '{' && value[index + 1] == '{')
                    || (value[index] == '}' && value[index + 1] == '}')))
            {
                index += 2;
                continue;
            }

            if (value[index] != '{')
            {
                index++;
                continue;
            }

            var tokenEnd = index;
            if (!TryReadPlaceholder(value, ref tokenEnd, out var placeholderIndex))
            {
                index++;
                continue;
            }

            seen.Add(placeholderIndex);
            highestPlaceholder = Math.Max(highestPlaceholder, placeholderIndex);
            index = tokenEnd;
        }

        for (var expected = 0; expected <= highestPlaceholder; expected++)
        {
            if (!seen.Contains(expected))
            {
                return false;
            }
        }

        nextPlaceholderIndex = highestPlaceholder + 1;
        return true;
    }

    private static bool TryAppendExistingTemplateToken(
        StringBuilder builder,
        string value,
        ref int index)
    {
        if (index + 1 < value.Length
            && ((value[index] == '{' && value[index + 1] == '{')
                || (value[index] == '}' && value[index + 1] == '}')))
        {
            builder.Append(value, index, 2);
            index += 2;
            return true;
        }

        if (value[index] != '{')
        {
            return false;
        }

        var tokenEnd = index;
        if (!TryReadPlaceholder(value, ref tokenEnd, out _))
        {
            return false;
        }

        builder.Append(value, index, tokenEnd - index);
        index = tokenEnd;
        return true;
    }

    private static void AppendProtectedLiteral(
        StringBuilder builder,
        string value,
        int startIndex,
        int count)
    {
        var index = startIndex;
        var end = startIndex + count;
        while (index < end)
        {
            if (TryAppendExistingTemplateToken(builder, value, ref index))
            {
                continue;
            }

            AppendLiteral(builder, value[index]);
            index++;
        }
    }

    private static void FlushLiteral(
        ICollection<TemplatePart> parts,
        StringBuilder literal)
    {
        if (literal.Length == 0)
        {
            return;
        }

        parts.Add(TemplatePart.Text(literal.ToString()));
        literal.Clear();
    }

    private static void AppendLiteral(
        StringBuilder builder,
        string value,
        int startIndex,
        int count)
    {
        for (var index = startIndex; index < startIndex + count; index++)
        {
            AppendLiteral(builder, value[index]);
        }
    }

    private static void AppendLiteral(StringBuilder builder, char character)
    {
        if (character is '{' or '}')
        {
            builder.Append(character);
        }

        builder.Append(character);
    }

    private static bool IsAsciiDigit(char character) => character is >= '0' and <= '9';

    // The shared file is also compiled into the Unity plugin, so it cannot
    // depend on Core's RenPyTextProtector. Follow the same balanced-token
    // principle here, including Ren'Py expression quotes and triple quotes.
    // An identifier/quoted/parenthesized start distinguishes interpolation
    // syntax from generic engines' visible numeric labels such as [12].
    private static int ReadInterpolationLength(string value, int start)
    {
        var first = start + 1;
        while (first < value.Length && value[first] is ' ' or '\t') first++;
        if (first >= value.Length || !(char.IsLetter(value[first])
                || value[first] is '_' or '\'' or '"' or '('))
        {
            return 0;
        }

        var brackets = 1;
        var parentheses = 0;
        var quote = '\0';
        var quoteLength = 0;
        var suffix = false;
        for (var index = first; index < value.Length; index++)
        {
            var character = value[index];
            if (character is '\r' or '\n') return -1;
            if (quote != '\0')
            {
                if (character == '\\') { index++; continue; }
                if (character != quote) continue;
                if (quoteLength == 3)
                {
                    if (index + 2 >= value.Length || value[index + 1] != quote || value[index + 2] != quote)
                        continue;
                    index += 2;
                }
                quote = '\0';
                continue;
            }

            // At the top level, conversions and format specifications end at
            // their first ']', as in Ren'Py's formatter. Quotes in a format
            // specification are ordinary format characters.
            if (suffix)
            {
                if (character == ']') return index - start + 1;
                continue;
            }
            if (character is '\'' or '"')
            {
                quote = character;
                quoteLength = index + 2 < value.Length && value[index + 1] == quote && value[index + 2] == quote ? 3 : 1;
                if (quoteLength == 3) index += 2;
                continue;
            }
            if (character == '(') { parentheses++; continue; }
            if (character == ')')
            {
                if (parentheses == 0) return -1;
                parentheses--;
                continue;
            }
            if (parentheses > 0) continue;
            if (character == '[') { brackets++; continue; }
            if (character == ']')
            {
                brackets--;
                if (brackets == 0) return index - start + 1;
                continue;
            }
            if (brackets == 1 && (character == ':'
                    || character == '!' && (index + 1 >= value.Length || value[index + 1] != '=')))
                suffix = true;
        }
        return -1;
    }

    private readonly struct TemplatePart
    {
        private TemplatePart(string literal, int placeholderIndex, bool isPlaceholder)
        {
            Literal = literal;
            PlaceholderIndex = placeholderIndex;
            IsPlaceholder = isPlaceholder;
        }

        public string Literal { get; }

        public int PlaceholderIndex { get; }

        public bool IsPlaceholder { get; }

        public static TemplatePart Text(string literal) => new(literal, -1, false);

        public static TemplatePart Placeholder(int index) => new(string.Empty, index, true);
    }
}
