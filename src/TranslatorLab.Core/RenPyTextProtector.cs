using System.Text;
using TranslatorLab.Shared;

namespace TranslatorLab.App;

internal sealed record ProtectedText(
    string Text,
    IReadOnlyDictionary<string, string> Tokens,
    string PlaceholderPrefix = "__RPT_",
    bool RpgMakerSyntax = false,
    bool RenPySyntax = false,
    bool RpgNarration = false);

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
            int literalBrackets = 0;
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
                if (rpgMakerSyntax && segment[index] == '<'
                    && RpgMakerTextSyntax.ExclamationLength(segment, index) is > 0 and var angleLength)
                {
                    AddToken("<");
                    builder.Append(segment.AsSpan(index + 1, angleLength - 2));
                    AddToken(">");
                    index += angleLength;
                    continue;
                }
                if (rpgMakerSyntax && segment[index] == '\u0001') tokenLength = 1;
                if (rpgMakerSyntax && segment[index] == '_')
                    tokenLength = RpgMakerTextSyntax.PopupTokenLength(segment, index);
                if (renPySyntax && QuotedSlot(segment,index))
                    tokenLength=4;
                // A displayed bracket pair is written [[label]. Mask both
                // delimiters, leaving the label visible in the same request.
                // A real interpolation consumes its own closing ']' below.
                else if (renPySyntax && segment[index]==']' && literalBrackets>0)
                {
                    literalBrackets--;
                    tokenLength=1;
                }
                else if (renPySyntax && segment[index] is '[' or '{')
                {
                    if (index+1<segment.Length && segment[index+1]==segment[index])
                    {
                        if (segment[index]=='[') literalBrackets++;
                        tokenLength=segment[index]=='{' ? Math.Max(2,RuntimeTextTemplate.ReadDoubledRenPyTag(segment,index)) : 2;
                    }
                    else if (segment[index]=='[') tokenLength=ReadRenPyInterpolationLength(segment,index);
                    else
                    {
                        // The tag body is not a quoted Python string. Apostrophes
                        // in link targets and font paths are ordinary characters.
                        for (int end=index+1;end<segment.Length;end++)
                        {
                            if (segment[end]=='}') { tokenLength=end-index+1; break; }
                            if (segment[end]!='[') continue;
                            if (end+1<segment.Length && segment[end+1]=='[') { end++; continue; }
                            int length=ReadRenPyInterpolationLength(segment,end);
                            if (length<=0) break;
                            end+=length-1;
                        }
                    }
                }
                else if (tokenLength == 0) tokenLength = ReadTokenLength(segment, index);
                if (tokenLength <= 0)
                {
                    builder.Append(segment[index++]);
                    continue;
                }
                AddToken(segment.Substring(index, tokenLength));
                index += tokenLength;
            }
        }
        if (rpgMakerSyntax && RpgMakerTextSyntax.TryNarration(source,out var start,out var end))
        {
            AddToken(source[..start]);
            builder.Append(source.AsSpan(start,end-start));
            AddToken(source[end..]);
            return new ProtectedText(builder.ToString(),tokens,placeholderPrefix,true,false,true);
        }
        AppendSegment(source, allowNameBox: true);
        return new ProtectedText(builder.ToString(), tokens, placeholderPrefix, rpgMakerSyntax, renPySyntax);
    }

    internal static bool DisplayControlOnly(string source)
    {
        if (source.AsSpan().IndexOfAny('[','{','%') < 0 || !HasSameRenPyControls(source,source)) return false;
        var masked = Protect(source,renPySyntax:true);
        if (masked.Tokens.Count == 0) return false;
        int offset = 0;
        foreach (var token in masked.Tokens.Keys)
        {
            int next = masked.Text.IndexOf(token, offset, StringComparison.Ordinal);
            if (next < 0 || Visible(masked.Text.AsSpan(offset, next - offset))) return false;
            offset = next + token.Length;
        }
        return !Visible(masked.Text.AsSpan(offset));

        static bool Visible(ReadOnlySpan<char> span)
        {
            foreach (var c in span)
                if (char.IsLetter(c) || char.IsSurrogate(c) || c is '[' or '{') return true;
            return false;
        }
    }

    public static string? Restore(string translated, ProtectedText protectedText)
    {
        var restored = RestoreCore(translated, protectedText.Tokens, protectedText.PlaceholderPrefix);
        if (restored is not null && protectedText.RenPySyntax)
        {
            var source = RestoreCore(protectedText.Text, protectedText.Tokens, protectedText.PlaceholderPrefix);
            if (source is null || !HasSameRenPyControls(source, restored)) return null;
        }
        if (restored is not null && protectedText.RpgNarration)
        {
            var prefix=protectedText.Tokens.Values.First();
            var suffix=protectedText.Tokens.Values.Last();
            if (!restored.StartsWith(prefix,StringComparison.Ordinal) || !restored.EndsWith(suffix,StringComparison.Ordinal)
                || restored.Length<=prefix.Length+suffix.Length
                || !RpgMakerTextSyntax.SafeNarrationBody(restored.AsSpan(prefix.Length,restored.Length-prefix.Length-suffix.Length)))
                return null;
            return restored;
        }
        // Name contents may be translated, but a generated '>' or a new escape
        // must not move the visible label outside its original control frame.
        if (restored is not null && protectedText.RpgMakerSyntax
            && (!HasValidNameBoxBoundaries(translated, protectedText)
                || !Protect(restored, rpgMakerSyntax: true).Tokens.Values.SequenceEqual(protectedText.Tokens.Values)))
            return null;
        return restored;
    }

    // Some marked strings are Python format templates before Ren'Py sees
    // them. Keep both quotes with each anonymous field as one ordered token.
    internal static bool QuotedSlot(string text,int i) =>
        i+3<text.Length && text[i+1]=='{' && text[i+2]=='}' &&
        (text[i],text[i+3]) is ('«','»') or ('“','”') or ('‘','’') or ('「','」')
            or ('『','』') or ('"','"') or ('\'','\'');

    private static bool SameQuotedTemplate(string source,string translation)
    {
        // Deliberately exclude mixed markup, interpolations, bare empty
        // tags and stray closing braces. Never evaluate a format expression.
        int next=0;
        bool Read(string text, bool original)
        {
            for(int i=0;i<text.Length;i++)
            {
                if(QuotedSlot(text,i))
                {
                    if(!original)
                    {
                        int field=source.IndexOf('{',next);
                        if(field<1 || !source.AsSpan(field-1,4).SequenceEqual(text.AsSpan(i,4)))return false;
                        next=field+3;
                    }
                    i+=3;
                }
                else if(text[i] is '{' or '}' or '[')return false;
            }
            return true;
        }
        return Read(source,true) && Read(translation,false) && source.IndexOf('{',next)<0;
    }

    private static string? NumberedUiShape(string text)
    {
        // Keep the ordered fields and separators. Other syntax is forbidden,
        // even if stripping letters would make {name} look like {}.
        var shape=new StringBuilder();
        bool label=false;
        for (int i=0; i<text.Length; i++)
        {
            if (char.IsLetter(text[i])) label=true;
            else if (text[i]==' ') continue;
            else if (text[i] is '+' or '·') shape.Append(text[i]);
            else if (text[i]=='{' && i+1<text.Length && text[i+1]=='}')
            {
                shape.Append("{}");
                i++;
            }
            else return null;
        }
        return label ? shape.ToString() : null;
    }

    // Ren'Py interpolates expressions before interpreting text tags. Check
    // both without evaluating Python. Manual entries may move expressions,
    // but neither change their multiplicity nor rewrite ordered text tags.
    internal static bool HasSameRenPyControls(string source, string translation, bool checkTemplateTags = true)
    {
        if (source.AsSpan().IndexOfAny('[','{')<0 && translation.AsSpan().IndexOfAny('[','{')<0)
            return true;
        int first=source.IndexOf('{');
        if (first>=0 && CommonGameUiTranslations.NumberedUiLabels.ContainsKey(source))
            return NumberedUiShape(source) is string shape && shape==NumberedUiShape(translation);
        if (first>0 && QuotedSlot(source,first-1))
            return SameQuotedTemplate(source,translation);
        var variables=new Dictionary<string,int>(StringComparer.Ordinal);
        var tags=new List<string>();
        int nextTag=0;
        bool doubled=false;
        bool Scan(string text,bool original)
        {
            int tagStart=-1;
            for (int i=0;i<text.Length;i++)
            {
                if (text[i]=='[')
                {
                    if (i+1<text.Length && text[i+1]=='[') { i++; continue; }
                    int length=ReadRenPyInterpolationLength(text,i);
                    if (length<=0) return false;
                    var expression=text.Substring(i,length);
                    int count=variables.GetValueOrDefault(expression);
                    if (!original && count==0) return false;
                    variables[expression]=count+(original?1:-1);
                    i+=length-1;
                }
                else if (tagStart>=0)
                {
                    if (text[i]!='}') continue;
                    if (i==tagStart+1) return false;
                    var tag=text.AsSpan(tagStart,i-tagStart+1);
                    if (original) tags.Add(tag.ToString());
                    else if (nextTag>=tags.Count || !tag.SequenceEqual(tags[nextTag++])) return false;
                    tagStart=-1;
                }
                else if (text[i]=='{')
                {
                    if (i+1<text.Length && text[i+1]=='{')
                    {
                        int length=checkTemplateTags ? RuntimeTextTemplate.ReadDoubledRenPyTag(text,i) : 0;
                        if (length==0) { i++; continue; }
                        var tag=text.AsSpan(i,length);
                        // Opaque tag attributes still obey the original
                        // interpolation grammar. Never skip an unclosed '['.
                        for (int j=i+2; j<i+length-2; j++)
                        {
                            if (text[j]!='[') continue;
                            if (text[j+1]=='[') { j++; continue; }
                            var nested=ReadRenPyInterpolationLength(text,j);
                            if (nested<=0 || j+nested>i+length-2) return false;
                            j+=nested-1;
                        }
                        doubled=true;
                        if (original) tags.Add(tag.ToString());
                        else if (nextTag>=tags.Count || !tag.SequenceEqual(tags[nextTag++])) return false;
                        i+=length-1;
                    }
                    else tagStart=i;
                }
            }
            return tagStart<0;
        }
        if (!Scan(source,true)) return false;
        if (ReferenceEquals(source,translation)) return true;
        return Scan(translation,false) && nextTag==tags.Count && variables.Values.All(count=>count==0)
            && (!doubled || !source.Contains("{0}",StringComparison.Ordinal)
                || RuntimeTextTemplate.PreservesNumericTemplate(source,translation));
    }

    // Limit historical quarantine to a confirmed UI template. Never infer
    // broken markup just from an escaped opening brace in ordinary prose.
    internal static bool DamagedUiTemplate(string[] parts, string translation)
    {
        if (parts.Length is not (4 or 5) || parts[2] != "ui") return false;
        var source = parts[^1];
        for (int i=0; (i=source.IndexOf("{{",i,StringComparison.Ordinal))>=0; i+=2)
            if (RuntimeTextTemplate.ReadDoubledRenPyTag(source,i)!=0)
                return !HasSameRenPyControls(source,translation);
        return false;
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
