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

    // Some show-text rows include a literal full stop or a second
    // ellipsis after the closing bracket. Only open the complete English
    // aside. Never treat a plugin argument or a nested slot as prose.
    // Keep a short delimiter between two complete asides together with
    // the adjacent brackets and wait. Never expose the delimiter as prose.
    internal static readonly Regex PauseRun = new(@"(?:\\\.)+|\][a-zA-Z ]?\\\.\[", RegexOptions.CultureInvariant);

    private static bool AsidePrefix(string s) => s.StartsWith(@"\.[...", StringComparison.Ordinal)
        || s.StartsWith(@"\[...", StringComparison.Ordinal);

    internal static bool TryPausedAside(string source, out int start, out int end)
    {
        start = end = 0;
        if (source.Length is < 18 or > 512) return false;
        if (!AsidePrefix(source))
        {
            // An author can omit the final stop after a complete sentence.
            // Require the MV/MZ wait, an internal sentence break and plain
            // prose on both sides. An isolated label remains opaque.
            if (!source.StartsWith(@"\.[", StringComparison.Ordinal) || source[^1] != ']'
                || !char.IsAsciiLetter(source[^2])) return false;
            var body = source[3..^1];
            if (!Regex.IsMatch(body, @"\A[A-Z][A-Za-z ,.!?'’\-]+\z", RegexOptions.CultureInvariant)
                || !Regex.IsMatch(body, @"[a-z][.!?] [A-Z]", RegexOptions.CultureInvariant)
                || ResourceName.IsMatch(body)) return false;
            var words = Regex.Matches(body, "[A-Za-z]+").Select(m => m.Value).ToArray();
            if (words.Length < 6 || words.Count(w => char.IsAsciiLetterLower(w[0])) < 3
                || words.Where(ProseWords.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
                return false;
            start = 3;
            end = source.Length - 1;
            return true;
        }
        int offset = source[1] == '.' ? 3 : 2;
        int close = source.IndexOf(']');
        if (close < 10 || !AsideBody(source[offset..close])) return false;
        if (source.AsSpan(close) is not ("]" or "]." or "]...]"))
        {
            var delimiter = PauseRun.Match(source, close);
            if (!delimiter.Success || delimiter.Index != close || delimiter.Length < 4) return false;
            int next = close + delimiter.Length;
            close = source.IndexOf(']', next);
            if (close <= next || source.AsSpan(close) is not ("]" or "]." or "]...]")
                || !AsideBody(source[next..close])) return false;
        }
        start = offset;
        end = close;
        return true;

        static bool AsideBody(string body)
        {
            if (!body.StartsWith("...", StringComparison.Ordinal) || !body.EndsWith("...", StringComparison.Ordinal)
                || !PauseRun.Split(body).All(part => SafeNarrationBody(part))
                || ResourceName.IsMatch(PauseRun.Replace(body, " "))
                || !Regex.IsMatch(body, @"\A(?:[A-Za-z .,!?'\-’]|\\\.)+\z", RegexOptions.CultureInvariant))
                return false;
            var words = Regex.Matches(body, "[A-Za-z]+");
            return words.Count >= 4 && words.Count(w => char.IsAsciiLetterLower(w.Value[0])) >= 2;
        }
    }

    internal static bool MatchesPausedAside(string source, string translated, int start, int end)
    {
        if (translated.Length <= start + source.Length - end
            || !translated.StartsWith(source[..start], StringComparison.Ordinal)
            || !translated.EndsWith(source[end..], StringComparison.Ordinal)) return false;
        var body = translated.Substring(start, translated.Length - start - (source.Length - end));
        return PauseRun.Matches(source[start..end]).Select(m => m.Value)
            .SequenceEqual(PauseRun.Matches(body).Select(m => m.Value))
            && PauseRun.Split(body).All(part => SafeNarrationBody(part));
    }

    // MV/MZ can split one aside over adjacent 401 commands. Only handle
    // the plain English fragments. A variable, tag or path keeps the usual
    // tokenizer, and each fragment remains on its own source row.
    internal static bool TryAsideFragment(string text, out bool opening)
    {
        opening = text.StartsWith(@"\.[", StringComparison.Ordinal);
        if (text.Length is < 6 or > 512 || !opening && !text.EndsWith("..]", StringComparison.Ordinal))
            return false;
        var body = opening ? text[3..] : text[..^1];
        return Regex.IsMatch(body, @"\A[A-Za-z .,!?…'\-’]+\z", RegexOptions.CultureInvariant)
            && Regex.IsMatch(body, "[A-Za-z]{3}", RegexOptions.CultureInvariant)
            && !ResourceName.IsMatch(body)
            && (!opening || body.Contains(' '));
    }

    // A trailing ellipsis alone is an easy answer for short fragments.
    // Keep it local alongside the closing delimiter only when the whole
    // row is ordinary lowercase prose. Leave proper names and cries alone.
    internal static bool ShortAsideTail(string source) =>
        source.Length is >= 12 and <= 80 && source.EndsWith("...]", StringComparison.Ordinal)
        && Regex.IsMatch(source, @"\A[a-z]{2,}(?: [a-z]{2,}){0,4}\.\.\.\]\z",
            RegexOptions.CultureInvariant);

    private static bool DamagedAside(string source, string translated)
    {
        if (TryAsideFragment(source, out var opening))
        {
            if (translated.AsSpan().IndexOfAny("[]【】［］") < 0
                && translated.Any(c => c is >= '\u3400' and <= '\u9fff')
                && (!opening || translated.StartsWith(@"\.", StringComparison.Ordinal))) return true;
            if (!opening && ShortAsideTail(source)
                && (translated == source && source.Contains(' ')
                    || Regex.IsMatch(translated, @"\A[.… ]+\]\z"))) return true;
        }
        // A single complete bracket pair lost on both ends in an older
        // plain-text draft. Do not open a generic expression or plugin code.
        return source.StartsWith(@"\.[", StringComparison.Ordinal) && source.EndsWith(']')
            && source.Length is >= 18 and <= 512
            && translated.StartsWith(@"\.", StringComparison.Ordinal)
            && translated.AsSpan().IndexOfAny("[]【】［］") < 0
            && translated.Any(c => c is >= '\u3400' and <= '\u9fff')
            && Regex.IsMatch(source[3..^1], @"\A[A-Za-z .,!?…'\-’]+\z", RegexOptions.CultureInvariant)
            && !ResourceName.IsMatch(source[3..^1])
            && Regex.Matches(source, "[A-Za-z]+").Count >= 4;
    }

    private static bool EchoedAside(string source, string translated)
    {
        if (!TryPausedAside(source, out var start, out var end)) return false;
        // Older drafts may only have normalized spaces or ellipses. If the
        // first of two asides translated, the second can still be opaque.
        static IEnumerable<string> Words(string s) => Regex.Matches(s, "[A-Za-z]+").Select(m => m.Value);
        static bool Echo(string s, string t) => !t.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c))
            && Words(s).SequenceEqual(Words(t), StringComparer.OrdinalIgnoreCase);
        if (Echo(source, translated)) return true;
        if (!MatchesPausedAside(source, translated, start, end)) return false;
        var body = translated.Substring(start, translated.Length - start - (source.Length - end));
        return PauseRun.Split(source[start..end]).Zip(PauseRun.Split(body))
            // The pause and both brackets can survive even if the model
            // drops a complete sentence. Leave short beats and symbols alone.
            .Any(pair => Words(pair.First).Count() >= 4
                && (Echo(pair.First, pair.Second)
                    || pair.Second.All(c => char.IsWhiteSpace(c) || char.IsPunctuation(c))));
    }

    // Some event pages display speech inside literal angle brackets.
    // Require a whole unadorned sentence, never a tag embedded in a string.
    // Keep plugin arguments, assets and nested delimiters opaque.
    private static readonly Regex AngleSentence = new(
        @"\A<(?:\.{3}|…)?[A-Za-z][A-Za-z ,.!?…’'\-]*~?[.!?…]+>\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex AngleEffects = new(
        @"\A\\SE\[[A-Za-z0-9 _\-]{1,128}\](?:\\CE\[[0-9]{1,6}\])?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex TagHead = new(
        @"\A<(?:html|body|div|span|a|p|b|em|u|br|img|input|button|label|font|ruby|style|script|link|title|meta|table|color|wordwrap|plugin|switch|event|var|set|if|eval|custom|tag)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Only a self-contained ordinal in prose may carry digits. Do not
    // admit arbitrary numbers, time, button IDs or plugin parameters.
    private static readonly Regex Ordinal = new(
        @"(?<= )[1-9][0-9]{0,2}(?:st|nd|rd|th)(?= )", RegexOptions.CultureInvariant);
    private static readonly Regex ArticlePhrase = new(
        @"\AA (?!(?:href|id|name|title|target|rel|style|class|download|onclick) )[a-z]{2,} (?:of|to|in|on|for|from|with) [a-z ]+~[!?]+\z",
        RegexOptions.CultureInvariant);

    internal static bool MatchesAngle(string original, string translated)
    {
        var close = original.IndexOf('>');
        if (close <= 0) return false;
        var suffix = original[close..];
        if (translated.Length <= 1 + suffix.Length || translated[0] != '<'
            || !translated.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var body = translated[1..^suffix.Length];
        if (!SafeAngleBody(body)) return false;
        static IEnumerable<string> Numbers(string s) => Regex.Matches(s, @"\d+").Select(m => m.Value);
        return Numbers(original[1..close]).SequenceEqual(Numbers(body));
    }

    internal static bool SafeAngleBody(ReadOnlySpan<char> body)
    {
        if (!SafeNarrationBody(body) || body.IndexOfAny("=/_$@:\"\u2028\u2029") >= 0) return false;
        foreach (var c in body)
            if (char.IsControl(c)) return false;
        return !TagHead.IsMatch("<" + body.TrimStart().ToString()) || ArticlePhrase.IsMatch(body);
    }

    internal static bool TryAngleNarration(string source, out int start, out int end)
    {
        start = end = 0;
        if (source.Length is < 15 or > 672 || source[0] != '<') return false;
        int close = source.IndexOf('>');
        if (close is < 14 or > 511 || close + 1 < source.Length && !AngleEffects.IsMatch(source.AsSpan(close + 1)))
            return false;
        // Apostrophes in contractions can look like unterminated HTML
        // quotes. Detect the sentence before generic tag parsing and keep
        // the closing delimiter and any known effects together.
        var frame = source[..(close + 1)];
        bool article = ArticlePhrase.IsMatch(frame.AsSpan(1, close - 1));
        if (!AngleSentence.IsMatch(Ordinal.Replace(frame, "ordinal", 1)) || (!article && TagHead.IsMatch(frame))
            || frame.StartsWith("<i ", StringComparison.Ordinal)
            || ResourceName.IsMatch(frame)) return false;
        var words = Regex.Matches(frame, "[A-Za-z]+").Select(m => m.Value).ToArray();
        if (words.Length < 6 || words.Count(w => char.IsAsciiLetterLower(w[0])) < 3
            || words.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 5
            || (!article && words.Where(ProseWords.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2))
            return false;
        start = 1;
        end = close;
        return true;
    }

    internal static bool SafeNarrationBody(ReadOnlySpan<char> text) =>
        !text.Trim().IsEmpty && text.IndexOfAny("[]\\{}<>%\r\n\t")<0;

    // In MV/MZ bare square brackets can be printed by an item description
    // or a message. Only admit plain labels. In particular, an escape's
    // arguments, nested expressions, format fields and assets are opaque.
    private static readonly Regex CompactStat = new(
        @"^(?:HP|MP|TP|ATK|DEF|MAT|MDF|AGI|LUK|EXP):[+-]?[0-9]+%?(?:up|down)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex LabelExpression = new(
        @"^(?:color|font|style|var|set|goto) |\b(?:if|else|lambda|return|eval)\b|[A-Za-z0-9_]\("
        + @"|(?<![0-9])%|%[0-9diouxXeEfgGcrsa]"
        + @"|[.](?![0-9]|$)|(?<![0-9])[.][0-9]|\+(?![0-9])",
        RegexOptions.CultureInvariant);
    // A slash ordinarily means an asset path. Only open unambiguous pairs
    // of UI actions and preserve their separator alongside numeric amounts.
    private static readonly Regex UiPair = new(
        @"\b(?:on/off|off/on|yes/no|no/yes|enable/disable|show/hide|hide/show"
        + @"|(?:showing|displaying)/(?:temporarily )?hiding"
        + @"|(?:text|message) (?:skip|hide)/(?:text|message) (?:skip|hide)"
        + @"|(?:sound effects|music|voice)/(?:audio|sound) (?:settings|options))\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    internal static readonly Regex BracketLiteral = new(
        @"/|[①-⑳](?:-[0-9]+)?|[+-]?[0-9]+(?:[.,][0-9]+)?%?", RegexOptions.CultureInvariant);

    // A status line can contain both literal brackets and indexed colour
    // commands. An apostrophe in its English caption is not a script quote.
    // Match the full display shape on both passes, never a nested expression.
    private static readonly Regex ColouredStatus = new(
        @"\A\[(?<caption>\p{L}[\p{L}\p{M} '’.-]{0,63}[:：] ?)(?<open>\\[Cc]\[[0-9]{1,4}\])"
        + @"(?<value>\p{L}[\p{L}\p{M} '’.-]{0,63}(?:\( *\p{L}[\p{L}\p{M} '’.-]{0,31}\)|（ *\p{L}[\p{L}\p{M} '’.-]{0,31}）)?)"
        + @"(?<reset>\\[Cc]\[0\])\]\z", RegexOptions.CultureInvariant);

    internal static Match MatchColouredStatus(string text) =>
        text.Length is >= 15 and <= 200 && text[0] == '[' && text.EndsWith("]]", StringComparison.Ordinal)
            ? ColouredStatus.Match(text) : Match.Empty;

    internal static int VisibleBracketLength(string text, int start, bool translated = false)
    {
        if (text[start] != '[' || start > 0 && (text[start - 1] is '[' or '\\' or '$' or '_'
            || char.IsAsciiLetterOrDigit(text[start - 1]))) return 0;
        int end = text.IndexOf(']', start + 1, Math.Min(256, text.Length - start - 1));
        if (end <= start + 1 || end + 1 < text.Length && text[end + 1] == ']') return 0;
        var body = text.AsSpan(start + 1, end - start - 1).Trim();
        if (body.Contains('/') && (body.Count('/') > 1 || !translated && !UiPair.IsMatch(body))) return 0;
        int letters = 0, words = 0, parentheses = 0;
        bool inWord = false, eastAsian = false;
        foreach (var c in body)
        {
            if (char.IsLetter(c))
            {
                eastAsian |= c is >= '\u3040' and <= '\u9fff' or >= '\uac00' and <= '\ud7af';
                if (!inWord) words++;
                letters++;
                inWord = true;
                continue;
            }
            inWord = false;
            if (char.IsAsciiDigit(c) || c is >= '①' and <= '⑳' or ' ' or '\u00a0' or '.' or ',' or ':' or '!' or '?'
                or '，' or '：' or '。' or '、' or '！' or '？' or '…' or '\'' or '’' or '·'
                or '%' or '+' or '-' or '–' or '—' or '&' or '/') continue;
            if (c is '(' or '（') { if (++parentheses > 1) return 0; continue; }
            if (c is ')' or '）') { if (--parentheses < 0) return 0; continue; }
            return 0;
        }
        // A known label may become a single word in the target language.
        // Do not make [hero], [V001] and similar identifiers visible on input.
        if (letters == 0 || parentheses != 0 || LabelExpression.IsMatch(body)) return 0;
        if (!translated && !(eastAsian && letters >= 2)
            && !(words >= 2 && body.IndexOfAny(' ', '\u00a0') >= 0)
            && !CompactStat.IsMatch(body)) return 0;
        return end - start + 1;
    }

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

    internal static string EventVisibilityText(string kind, string context, string text)
    {
        var visible = VisibleMessageBody(text);
        // In 401/405 and 102 a double dash can introduce interrupted speech.
        // Validate the words through the usual filters. Keep the original
        // punctuation and controls in the key. Never relax database fields.
        if (!visible.StartsWith("--", StringComparison.Ordinal)
            || !(kind == "dialogue" && context is "event:show-text" or "event:scrolling-text"
                 || kind == "menu" && context == "event:show-choices"))
            return visible;

        var body = visible[2..].TrimStart();
        if (body.Length == 0 || !char.IsLetter(body[0]) || body.EndsWith("--", StringComparison.Ordinal)
            || body.AsSpan().IndexOfAny("/\\_=<>[]{}") >= 0)
            return visible;
        // "--debug" and "--switch value" have no evidence of speech.
        return ".?!…！？。".Contains(body[^1]) || char.IsUpper(body[0]) && body.Any(char.IsWhiteSpace)
            ? body : visible;
    }

    private static string VisibleMessageBody(string text)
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
            return body.Length > 2 && body[0] == '<'
                && (ExclamationLength(body, 0) == body.Length || TryAngleNarration(body, out _, out _))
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

    internal static bool HasUntranslatedVisibleText(string source, string translated, string targetLanguage,
        string kind = "dialogue", string sourceLanguage = "auto") =>
        HasResidue(source, translated, targetLanguage, legacy: false)
        || HasUntranslatedVisibleBracket(source, translated, targetLanguage, kind, sourceLanguage);

    // Restrict retries to unchanged English prose and game labels. Acronyms
    // and proper names can legitimately be identical in the target language.
    private static readonly HashSet<string> LabelWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "recovery", "restore", "restores", "cure", "cures", "regen", "rate", "cost",
        "increase", "increases", "decrease", "decreases", "health", "damage", "resistance",
        "debuff", "combo", "item", "items", "event", "events", "version", "game", "settings",
        "options", "stage", "battle", "attack", "defense", "defence", "action", "ignores",
        "unlock", "condition", "conditions", "skill", "experience", "points", "earning",
        "small", "medium", "large", "full", "up", "down",
    };

    internal static bool HasUntranslatedVisibleBracket(string source, string translated, string targetLanguage,
        string kind = "dialogue", string sourceLanguage = "auto")
    {
        if (kind == "dialogue" && (sourceLanguage is "en" or "auto")
            && (source.StartsWith('<') || source.StartsWith(@"\.[", StringComparison.Ordinal)
                || source.StartsWith(@"\[...", StringComparison.Ordinal) || source.EndsWith("..]", StringComparison.Ordinal))
            && targetLanguage.Replace('_', '-').Split('-')[0].Equals("zh", StringComparison.OrdinalIgnoreCase)
            && (source.StartsWith('<') && source == translated && TryAngleNarration(source, out _, out _)
                || DamagedAside(source, translated) || EchoedAside(source, translated))) return true;
        if (!source.Contains('[') || !translated.Contains('[')
            || targetLanguage.Trim().Split('-', '_')[0].ToLowerInvariant() is not ("zh" or "ja" or "ko" or "ru")
            || TryNarration(source, out _, out _)
            || kind == "name" && TryPausedAside(source, out _, out _)) return false;
        // Colour commands contain their own brackets, so the flat label
        // reader below cannot see an unchanged caption around the value.
        if (kind == "dialogue" && sourceLanguage is "en" or "auto"
            && source == translated && MatchColouredStatus(source) is { Success: true } status
            && targetLanguage.Trim().Split('-', '_')[0].Equals("zh", StringComparison.OrdinalIgnoreCase)
            && !source.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c)))
        {
            var caption = status.Groups["caption"].Value;
            if (Regex.Matches(caption, "[A-Za-z]+").Any(word => LabelWords.Contains(word.Value))
                || Regex.IsMatch(caption, @"['’]s +[a-z]{4,}\b", RegexOptions.CultureInvariant))
                return true;
        }
        for (int i = 0; i < source.Length;)
        {
            if (source[i] == '[' && VisibleBracketLength(source, i) is > 0 and var length)
            {
                var label = source.Substring(i, length);
                if (translated.Contains(label, StringComparison.Ordinal)
                    && !label.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c))
                    && (CompactStat.IsMatch(label.AsSpan(1, length - 2).Trim())
                        || UiPair.IsMatch(label)
                        || label.Any(char.IsAsciiDigit) && Regex.IsMatch(label, "[A-Za-z]{3}")
                        || Regex.Matches(label, "[A-Za-z]+").Any(word =>
                            LabelWords.Contains(word.Value) || DisplayRoles.Contains(word.Value)
                            || char.IsLower(word.Value[0]) && ProseWords.Contains(word.Value))))
                    return true;
                i += length;
                continue;
            }
            // Skip whole commands, tags and nested variables just as Protect
            // does. An English-looking asset argument is not visible prose.
            if (source[i] == '\\' && TryReadNameBox(source, i, out var box)) i += box.Length;
            else i += Math.Max(1, RenPyTextProtector.ReadTokenLength(source, i));
        }
        return false;
    }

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
