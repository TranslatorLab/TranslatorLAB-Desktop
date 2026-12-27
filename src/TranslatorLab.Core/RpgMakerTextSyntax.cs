using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Explicit RPG Maker/Yanfly syntax only. Callers opt in after engine detection;
// literal backslash text in Ren'Py must not acquire these semantics.
internal static class RpgMakerTextSyntax
{
    internal const int Version = 2;

    // Standalone narration is distinct from an escape's argument or a
    // variable expression. Require prose ending in sentence punctuation.
    internal static bool TryNarration(string source, out int start, out int end)
    {
        start=end=0;
        if (!source.Contains('[')) return false;
        int i=0;
        while (i<source.Length)
        {
            if (source[i]==' ') { i++; continue; }
            if (source[i]=='\\' && i+1<source.Length && source[i+1] is '.' or '!' or '|' or '^' or '>' or '<')
            { i+=2; continue; }
            break;
        }
        int j=source.Length-1;
        while(j>i && source[j]==' ') j--;
        if(j<=i+2 || source[i]!='[' || source[j]!=']') return false;
        start=i+1;
        end=j;
        while(start<end && source[start]==' ') start++;
        while(end>start && source[end-1]==' ') end--;
        var body=source.AsSpan(start,end-start);
        if(body.IsEmpty || body[^1] is not ('.' or '!' or '?' or '…' or '。' or '！' or '？')) return false;
        if(!SafeNarrationBody(body))return false;
        bool letters=false;
        foreach(var ch in body)
        {
            if(char.IsLetter(ch))letters=true;
            if(ch is '=' or '_' or '/' or '$' or '@' or ':' or '(' or ')' or '*')return false;
        }
        return letters && !ResourceName.IsMatch(source[start..end]);
    }

    internal static bool SafeNarrationBody(ReadOnlySpan<char> text) =>
        !text.Trim().IsEmpty && text.IndexOfAny("[]\\{}<>%\r\n\t")<0;
    internal readonly record struct NameBox(int PrefixLength, int BodyLength)
    {
        public int Length => PrefixLength + BodyLength + 1;
    }

    private static readonly HashSet<string> NameCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "NAME", "N", "N1", "N2", "N3", "N4", "N5", "NC", "NR",
        "ND", "ND1", "ND2", "ND3", "ND4", "ND5", "NDC", "NDR",
        "NT", "NT1", "NT2", "NT3", "NT4", "NT5", "NTC", "NTR",
    };
    private static readonly Regex NonNameText = new(
        @"\\(?:[A-Za-z]+\[[^\]\r\n]*\]|(?:FR|FB|FI)|[A-Za-z]+|[$.|^!><{}\\])|\[[^\]\r\n]*\]|\{[^}\r\n]*\}|%\d+",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex ResourceName = new(
        @"(?:https?://|[/\\]|\.(?:png|jpe?g|webp|gif|ogg|wav|mp3|ttf|otf|rpgmvp|rpgmvo)\b)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Admission sees only the displayed text. Original bytes (including
    // waits, audio names and common-event IDs) stay in the cache/template.
    private static readonly Regex DisplayCode = new(
        @"(?<!\\)\\(?:[A-Za-z]+\[[^\]\r\n]*\]|[.!|^><{}\x24]|[Gg]\b)|<(?:WordWrap|c:[0-9|, ]+)>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // A short exclamation between angle brackets is prose. Keep real
    // plugin tags, attributes, asset names and empty frames opaque.
    private static readonly Regex Exclamation = new(
        @"\G<[\p{L}][\p{L} \-]{0,63}[!?！？。]+>", RegexOptions.CultureInvariant);

    internal static int ExclamationLength(string source, int start) => Exclamation.Match(source, start).Length;

    internal static string MessageValidationText(string kind, string context, string text) =>
        kind == "dialogue" && context == "event:show-text" && text.Contains('\u0001')
            ? text.Replace('\u0001', ' ') : text;

    internal static string EventVisibilityText(string text)
    {
        if (!text.Contains('\\') && !text.Contains('<')) return VisibleBody(text);
        // Strip only a recognized name box. A variable in a name box is not
        // a literal name and is resolved by the engine at display time.
        var plain = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == '\\' && (i == 0 || text[i - 1] != '\\'))
            {
                if (TryReadNameBox(text, i, out var box)) { i += box.Length; continue; }
                if (FontCodeLength(text, i) is > 0 and var length) { i += length; continue; }
            }
            plain.Append(text[i++]);
        }
        return VisibleBody(DisplayCode.Replace(plain.ToString(), "").Trim());

        static string VisibleBody(string body)
        {
            // Repeated trailing slashes can be punctuation. Never accept a
            // path by removing its directory separators or extension.
            if (body.EndsWith("//", StringComparison.Ordinal)) body = body.TrimEnd('/');
            return body.Length > 2 && body[0] == '<' && ExclamationLength(body, 0) == body.Length
                ? body[1..^1] : body;
        }
    }

    // GetInformation substitutes these fields before drawing the popup.
    // Do not mistake the suffix of a regular identifier for a placeholder.
    private static readonly Regex PopupToken = new(
        @"\G(?<![A-Za-z0-9_])_(?:actor|aicon|class|name|icon|num|desc1|desc2)(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant);

    internal static int PopupTokenLength(string source, int start) => PopupToken.Match(source, start).Length;

    // The response guard deliberately targets ordinary prose, not every Latin
    // name/brand. Migration has stronger provenance: an old opaque token could
    // never have been an intentional per-word choice by its provider.
    private static readonly HashSet<string> ProseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "I", "you", "he", "she", "it", "we", "they", "who", "what", "why", "when", "where", "how",
        "the", "a", "an", "and", "but", "or", "this", "that", "these", "those", "is", "am", "are",
        "was", "were", "be", "been", "being", "do", "does", "did", "have", "has", "had", "will",
        "would", "can", "could", "should", "must", "may", "might", "not", "no", "yes", "hey",
        "hello", "thanks", "thank", "please", "sorry", "go", "come", "look", "listen", "wait",
        "stop", "move", "play", "probably", "really", "just", "get", "got", "make", "let", "shut",
        "all", "some", "any", "never", "always", "only", "still", "very", "here", "there",
    };
    private static readonly HashSet<string> DisplayRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "girl", "boy", "man", "woman", "person", "stranger", "guard", "shopkeeper", "merchant",
        "soldier", "customer", "clerk", "teacher", "student", "driver", "waiter", "waitress",
    };

    internal static int FontCodeLength(string source, int start)
    {
        if (start + 2 >= source.Length || source[start] != '\\'
            || char.ToUpperInvariant(source[start + 1]) != 'F'
            || char.ToUpperInvariant(source[start + 2]) is not ('B' or 'I' or 'R')) return 0;
        var end = start + 3;
        while (end < source.Length && char.IsAsciiLetter(source[end])) end++;
        // An unfamiliar parameterized command is opaque metadata. Do not turn
        // \FRAME[file.png] into a guessed font prefix plus translatable path.
        if (end > start + 3 && end < source.Length && source[end] is '[' or '<') return 0;
        return 3;
    }

    internal static bool TryReadNameBox(string source, int start, out NameBox box)
    {
        box = default;
        if (start >= source.Length || source[start] != '\\') return false;
        var opening = start + 1;
        while (opening < source.Length && opening - start <= 4
               && char.IsAsciiLetterOrDigit(source[opening])) opening++;
        if (opening >= source.Length || source[opening] != '<'
            || !NameCodes.Contains(source[(start + 1)..opening])) return false;
        var closing = source.IndexOf('>', opening + 1);
        if (closing < 0) return false;
        var body = source.AsSpan(opening + 1, closing - opening - 1);
        if (body.IndexOfAny('\r', '\n', '<') >= 0) return false;
        box = new NameBox(opening - start + 1, body.Length);
        return true;
    }

    internal static bool HasVisibleName(string body)
    {
        // Do not strip a drive or UNC path into what looks like a speaker.
        if (body.Contains(@":\",StringComparison.Ordinal) || body.StartsWith(@"\\",StringComparison.Ordinal))
            return false;
        var visible=NonNameText.Replace(body,"");
        return !ResourceName.IsMatch(visible) && visible.Any(char.IsLetter);
    }

    internal static bool HasLegacyProtectionResidue(string source, string translated, string targetLanguage, int previousVersion=0) =>
        (previousVersion<1 && HasResidue(source, translated, targetLanguage, legacy: true))
        || (previousVersion<2 && UntranslatedNarration(source,translated,targetLanguage));

    private static bool UntranslatedNarration(string source,string translated,string targetLanguage)
    {
        if(!string.Equals(source,translated,StringComparison.Ordinal) ||
            !TryNarration(source,out var start,out var end)) return false;
        var target=targetLanguage.Split('-','_')[0].ToLowerInvariant();
        return target is "zh" or "ja" or "ko" or "ru"
            && source[start..end].Any(char.IsAsciiLetter)
            && !source[start..end].Any(ch=>char.IsLetter(ch) && !char.IsAsciiLetter(ch));
    }

    internal static bool HasUntranslatedVisibleText(string source, string translated, string targetLanguage) =>
        HasResidue(source, translated, targetLanguage, legacy: false);

    private static bool HasResidue(string source, string translated, string targetLanguage, bool legacy)
    {
        var target = targetLanguage.Trim().Replace('_', '-').Split('-')[0].ToLowerInvariant();
        if (target is not ("zh" or "ja" or "ko" or "ru")) return false;
        for (var index = 0; index < source.Length; index++)
        {
            if (source[index] != '\\') continue;
            if (index + 1 < source.Length && source[index + 1] == '\\') { index++; continue; }
            if (TryReadNameBox(source, index, out var box))
            {
                var body = source.Substring(index + box.PrefixLength, box.BodyLength);
                var visible = NonNameText.Replace(body, "").Trim();
                var words = Regex.Matches(visible, "[A-Za-z]+").Select(match => match.Value).ToArray();
                if (words.Length > 0 && HasVisibleName(body)
                    && (legacy || words.Any(DisplayRoles.Contains))
                    && translated.Contains(source.Substring(index, box.Length), StringComparison.Ordinal)) return true;
                index += box.Length - 1;
                continue;
            }
            var prefix = FontCodeLength(source, index);
            if (prefix == 0) continue;
            var end = index + prefix;
            while (end < source.Length && char.IsAsciiLetter(source[end])) end++;
            if (end == index + prefix) continue;
            var word = source[(index + prefix)..end];
            if (legacy || ProseWords.Contains(word))
            {
                var token = source[index..end];
                for (var position = translated.IndexOf(token, StringComparison.Ordinal); position >= 0;
                     position = translated.IndexOf(token, position + token.Length, StringComparison.Ordinal))
                    if (legacy || position + token.Length == translated.Length
                        || !char.IsAsciiLetter(translated[position + token.Length])) return true;
            }
            index = end - 1;
        }
        return false;
    }
}
