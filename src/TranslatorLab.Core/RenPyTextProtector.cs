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

    public static ProtectedText Protect(string source, bool rpgMakerSyntax = false, bool renPySyntax = false) =>
        ProtectCore(source, rpgMakerSyntax, renPySyntax, null);

    // A run of decorative glyphs enclosed by explicit colour/reset pairs
    // is one literal. Keeping its original bytes together prevents the model
    // from reproducing dozens of marker pairs or rewriting the glyphs.
    private static int RpgColourRun(ReadOnlySpan<char> text)
    {
        int consumed = 0;
        while (text.Length >= 11 && text[0] == '\\' && text[1] is 'C' or 'c' && text[2] == '[')
        {
            int pos = 3;
            while (pos < text.Length && pos < 7 && char.IsAsciiDigit(text[pos])) pos++;
            if (pos == 3 || pos == text.Length || text[pos++] != ']') break;
            int start = pos;
            while (pos < text.Length && text[pos] is '♥' or '♡' or '❤' or '★' or '☆' or '♪' or '♫')
            {
                pos++;
                if (pos < text.Length && text[pos] is '\uFE0E' or '\uFE0F') pos++;
            }
            if (pos == start || !text[pos..].StartsWith(@"\C[0]", StringComparison.OrdinalIgnoreCase)) break;
            consumed += pos + 5;
            text = text[(pos + 5)..];
        }
        return consumed;
    }

    private static ProtectedText ProtectCore(string source, bool rpgMakerSyntax, bool renPySyntax, string[]? originalRpgTokens)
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
            bool fileTime = renPySyntax && segment.StartsWith(FileTimeTag, StringComparison.Ordinal);
            for (var index = 0; index < segment.Length;)
            {
                if (rpgMakerSyntax && segment[index] == '\\'
                    && RpgColourRun(segment.AsSpan(index)) is > 0 and var run)
                {
                    AddToken(segment.Substring(index, run));
                    index += run;
                    continue;
                }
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
                if (rpgMakerSyntax && allowNameBox && segment[index] == '['
                    && RpgMakerTextSyntax.VisibleBracketLength(segment, index,
                        originalRpgTokens != null && tokens.Count < originalRpgTokens.Length
                            && originalRpgTokens[tokens.Count] == "[") is > 0 and var labelLength)
                {
                    AddToken("[");
                    var body = segment.Substring(index + 1, labelLength - 2);
                    var position = 0;
                    foreach (var literal in RpgMakerTextSyntax.BracketLiteral.EnumerateMatches(body))
                    {
                        builder.Append(body.AsSpan(position, literal.Index - position));
                        AddToken(body.Substring(literal.Index, literal.Length));
                        position = literal.Index + literal.Length;
                    }
                    builder.Append(body.AsSpan(position));
                    AddToken("]");
                    index += labelLength;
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
                    // Some authors write [[label]] instead of [[label].
                    // Keep the second literal close with the first, without
                    // consuming the close of a nested display bracket.
                    literalBrackets--;
                    tokenLength=literalBrackets==0 && index+1<segment.Length && segment[index+1]==']' ? 2 : 1;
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
                else if (fileTime && IsTimeDirective(segment, index)) tokenLength = 2;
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
        if (rpgMakerSyntax && RpgMakerTextSyntax.MatchColouredStatus(source) is { Success: true } status)
        {
            AddToken("[");
            builder.Append(status.Groups["caption"].Value);
            AddToken(status.Groups["open"].Value);
            builder.Append(status.Groups["value"].Value);
            AddToken(status.Groups["reset"].Value);
            AddToken("]");
            return new ProtectedText(builder.ToString(), tokens, placeholderPrefix, RpgMakerSyntax: true);
        }
        if (rpgMakerSyntax && originalRpgTokens == null
            && (RpgMakerTextSyntax.TryNarration(source, out var start, out var end)
                || RpgMakerTextSyntax.TryAngleNarration(source, out start, out end)
                || RpgMakerTextSyntax.TryPausedAside(source, out start, out end)))
        {
            AddToken(source[..start]);
            var prose = source[start..end];
            var offset = 0;
            foreach (var pause in RpgMakerTextSyntax.PauseRun.EnumerateMatches(prose))
            {
                builder.Append(prose.AsSpan(offset, pause.Index - offset));
                AddToken(prose.Substring(pause.Index, pause.Length));
                offset = pause.Index + pause.Length;
            }
            builder.Append(prose.AsSpan(offset));
            AddToken(source[end..]);
            return new ProtectedText(builder.ToString(),tokens,placeholderPrefix,true,false,true);
        }
        AppendSegment(source, allowNameBox: true);
        return new ProtectedText(builder.ToString(), tokens, placeholderPrefix, rpgMakerSyntax, renPySyntax);
    }

    // Ren'Py FileTime passes these fields to strftime. Do not extend the
    // general printf grammar: "%M" outside this tag need not be a minute.
    private const string FileTimeTag = "{#file_time}";
    private static bool IsTimeDirective(string value, int i) =>
        value[i] == '%' && i + 1 < value.Length && "aAwdbBmyYHIpMSfzZjUWcxXGuV%".Contains(value[i+1]);

    private static bool IsFileTimeFormat(string source)
    {
        if (!source.StartsWith(FileTimeTag, StringComparison.Ordinal)) return false;
        int fields = 0;
        for (int i = FileTimeTag.Length; i < source.Length; i++)
        {
            if (IsTimeDirective(source,i))
            {
                if (source[++i] != '%') fields++;
            }
            else if (!char.IsWhiteSpace(source[i]) && !",.:/-·".Contains(source[i])) return false;
        }
        return fields >= 2;
    }

    private static bool PreservesFileTime(string source, string translated)
    {
        if (source == translated) return true;
        if (!translated.StartsWith(FileTimeTag, StringComparison.Ordinal)) return false;
        // A localized date may change field order and use 年/月/日.
        // Keep the case-sensitive counts, including escaped percent signs.
        Span<int> fields = stackalloc int[128];
        fields.Clear();
        for (int i = FileTimeTag.Length; i < source.Length; i++)
            if (source[i] == '%') fields[source[++i]]++;
        for (int i = FileTimeTag.Length; i < translated.Length; i++)
        {
            if (translated[i] == '#') return false;
            if (translated[i] != '%') continue;
            if (!IsTimeDirective(translated,i) || --fields[translated[++i]] < 0) return false;
        }
        return !fields.ContainsAnyExcept(0);
    }

    internal static bool DisplayControlOnly(string source)
    {
        if (source.AsSpan().IndexOfAny('[','{','%') < 0 || !HasSameRenPyControls(source,source)) return false;
        if (source.StartsWith(FileTimeTag, StringComparison.Ordinal) && source.Contains('%'))
            return IsFileTimeFormat(source);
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
            if (protectedText.Tokens.Count > 2)
            {
                var original = RestoreCore(protectedText.Text, protectedText.Tokens, protectedText.PlaceholderPrefix);
                return original != null && RpgMakerTextSyntax.TryPausedAside(original, out var start, out var end)
                    && RpgMakerTextSyntax.MatchesPausedAside(original, restored, start, end) ? restored : null;
            }
            var prefix=protectedText.Tokens.Values.First();
            var suffix=protectedText.Tokens.Values.Last();
            if (!restored.StartsWith(prefix,StringComparison.Ordinal) || !restored.EndsWith(suffix,StringComparison.Ordinal)
                || restored.Length<=prefix.Length+suffix.Length
                || !RpgMakerTextSyntax.SafeNarrationBody(restored.AsSpan(prefix.Length,restored.Length-prefix.Length-suffix.Length)))
                return null;
            if (prefix == "<")
            {
                var original = RestoreCore(protectedText.Text, protectedText.Tokens, protectedText.PlaceholderPrefix);
                if (original == null || !RpgMakerTextSyntax.MatchesAngle(original, restored)) return null;
            }
            return restored;
        }
        // Name contents may be translated, but a generated '>' or a new escape
        // must not move the visible label outside its original control frame.
        if (restored is not null && protectedText.RpgMakerSyntax)
        {
            var original = protectedText.Tokens.Values.ToArray();
            if (!HasValidRpgBoundaries(translated, protectedText)
                || !ProtectCore(restored, true, false, original).Tokens.Values.SequenceEqual(original))
                return null;
        }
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
            // Only called for allowlisted labels. A hyphen in "sign-in"
            // belongs to the word, while the one between two fields is literal.
            else if (text[i]=='-' && i>0 && i+1<text.Length
                && char.IsAsciiLetter(text[i-1]) && char.IsAsciiLetter(text[i+1])) continue;
            else if (text[i] is ':' or '：') shape.Append(':');
            else if (text[i] is '+' or '·' or '/' or '-') shape.Append(text[i]);
            else if (text[i]=='{' && i+1<text.Length && text[i+1]=='}')
            {
                shape.Append("{}");
                i++;
            }
            else return null;
        }
        return label ? shape.ToString() : null;
    }

    // A compiled UI literal can be a complete sentence formatted before
    // display. Recognize only plain prose with one or two standalone slots.
    // Never make an empty Ren'Py tag legal in the general markup parser.
    private static int SentenceFields(string text, bool original)
    {
        if (text.Length is 0 or > 1000
            || original && text[0] != '{' && !char.IsAsciiLetterUpper(text[0])) return 0;
        int fields = 0, words = 0;
        int end = text.Length;
        if (end >= 2 && char.IsSurrogatePair(text, end - 2)
            && char.GetUnicodeCategory(text, end - 2) == System.Globalization.UnicodeCategory.OtherSymbol)
            end -= end >= 3 && text[end - 3] == ' ' ? 3 : 2;
        if (end == 0 || original && text[end - 1] is not ('.' or '!' or '?')) return 0;
        for (int i = 0; i < end; i++)
        {
            char c = text[i];
            if (original ? char.IsAsciiLetter(c) : char.IsLetter(c))
            {
                if (i == 0 || !char.IsLetter(text[i - 1])) words++;
            }
            else if (c == '{' && i + 1 < end && text[i + 1] == '}')
            {
                if (++fields > 2) return 0;
                if (original && (i > 0 && text[i - 1] != ' ' || i + 2 >= end
                    || text[i + 2] is not ('.' or ',' or '!' or '?') && !(i == 0 && text[i + 2] == ' ')))
                    return 0;
                i++;
            }
            else if (c == ' ' || c is '\'' or '’' && i > 0 && i + 1 < end
                && char.IsLetter(text[i - 1]) && char.IsLetter(text[i + 1])) continue;
            else if (c is '.' or ',' or '!' or '?')
            {
                if (original && i + 1 < end && char.IsAsciiLetter(text[i + 1])) return 0;
            }
            else if (original || c is not ('，' or '。' or '！' or '？' or '、' or '…')) return 0;
        }
        if (words == 0 || original && words == 1 && !text.AsSpan(0, end - 1).EndsWith(", {}")) return 0;
        return fields;
    }

    // Ren'Py interpolates expressions before interpreting text tags. Check
    // both without evaluating Python. Manual entries may move expressions,
    // but neither change their multiplicity nor rewrite ordered text tags.
    internal static bool HasSameRenPyControls(string source, string translation, bool checkTemplateTags = true)
    {
        if (source.AsSpan().IndexOfAny('[','{')<0 && translation.AsSpan().IndexOfAny('[','{')<0)
            return true;
        if (checkTemplateTags && IsFileTimeFormat(source) && !PreservesFileTime(source,translation)) return false;
        int first=source.IndexOf('{');
        if (first>=0 && CommonGameUiTranslations.NumberedUiLabels.ContainsKey(source))
        {
            // Generated stat gains keep the sign, field and separating space
            // together. Reviewed spellings still use the original shape check.
            if (checkTemplateTags && CommonGameUiTranslations.NumberedStatLabels.ContainsKey(source)
                && (!translation.StartsWith("+{} ", StringComparison.Ordinal)
                    || translation.Length <= 4 || !char.IsLetter(translation[4]))) return false;
            return NumberedUiShape(source) is string shape && shape==NumberedUiShape(translation);
        }
        if (first>0 && QuotedSlot(source,first-1))
            return SameQuotedTemplate(source,translation);
        if (first >= 0 && source.AsSpan(first).StartsWith("{}") && SentenceFields(source, true) is > 0 and var fields)
            return fields == SentenceFields(translation, false);
        if (first >= 0 && source.AsSpan(first).StartsWith("{}"))
        {
            if (RenPyUiCounters.IsLayout(source)) return RenPyUiCounters.Matches(source, translation);
            if (source == translation && RenPyUiCounters.IsLocalizedLayout(source)) return true;
        }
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
        if (IsFileTimeFormat(source)) return !HasSameRenPyControls(source,translation);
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

    private static bool HasValidRpgBoundaries(string translated, ProtectedText protectedText)
    {
        string? openingPlaceholder = null;
        foreach (var token in protectedText.Tokens.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (token.Value == "[")
            {
                openingPlaceholder = token.Key;
                continue;
            }
            if (openingPlaceholder != null && token.Value == "]")
            {
                int start = translated.IndexOf(openingPlaceholder, StringComparison.Ordinal) + openingPlaceholder.Length;
                int end = translated.IndexOf(token.Key, StringComparison.Ordinal);
                if (end <= start || translated.AsSpan(start, end - start).IndexOfAny('[', ']') >= 0) return false;
                if (protectedText.Text.StartsWith(openingPlaceholder, StringComparison.Ordinal)
                    && protectedText.Text.EndsWith(token.Key, StringComparison.Ordinal)
                    && (start != openingPlaceholder.Length || end + token.Key.Length != translated.Length)) return false;
                openingPlaceholder = null;
                continue;
            }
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

    internal static int ReadTokenLength(string source, int index)
    {
        if (source[index] is 'h' or 'H')
            return DisplayWebAddress.Length(source.AsSpan(index));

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
