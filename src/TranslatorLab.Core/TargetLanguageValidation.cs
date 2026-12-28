using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

/// <summary>
/// A conservative script mismatch check, not a general language detector. It
/// rejects obvious prose in the wrong language without requiring every
/// name, quoted term, number or placeholder to be translated.
/// </summary>
internal static class TargetLanguageValidation
{
    private static readonly Regex NonProse = new(
        @"(?:https?://|www\.)[^\s]+|__RPT[A-Za-z0-9_]*__|<[^>\r\n]*>|\{[^}\r\n]*\}|\[[^\]\r\n]*\]|%\([^)\r\n]+\)[#0 +\-]*\d*(?:\.\d+)?[A-Za-z]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Only machine drafts use these checks. An editor may have chosen to
    // preserve a quotation in another language.
    internal static bool HasUnexpectedDraftLanguage(string sourceLanguage, string targetLanguage,
        string kind, string source, string translation)
    {
        if (sourceLanguage is not ("en" or "auto") || targetLanguage is not ("zh-CN" or "zh-TW")
            || kind is not ("dialogue" or "menu" or "ui" or "description" or "text")
            || source is not { Length: > 0 and <= 1200 }
            || translation is not { Length: >= 5 and <= 2400 }) return false;

        if (translation.AsSpan().ContainsAnyInRange('\u3400', '\u9fff'))
            return translation.AsSpan().ContainsAnyInRange('가', '힣')
                && !ContainsHangul(source) && HasMixedKoreanClause(source, translation, kind);

        // A provider can change a few words, punctuation or even the tense
        // and still return a whole paragraph of English. Require independent
        // sentence evidence on both sides, unlike the short exact-echo check.
        if (kind != "dialogue" || source.Length < 40
            || !RenPyTextProtector.HasSameRenPyControls(source, translation)) return false;
        if (CopiedDialogueTail(source,translation)) return true;
        var original = VisibleProse(source).TrimEnd(' ', '\r', '\n', '\t', '"', '\'', '”', '’', ')');
        if (original.Length < 40 || original[^1] is not ('.' or '?' or '!' or '…')
            || !EnglishProse(original, 12, 10, 3)) return false;
        var result = VisibleProse(translation).Trim();
        if (EnglishProse(result, 8, 7, 2)) return true;

        // A stray stammer from another row is especially easy to mistake
        // for a valid short reply. Require a substantial paragraph and the
        // repeated initial, so names, initials and ellipses remain usable.
        if (result.Length is < 5 or > 24 || !EnglishProse(original, 30, 18, 6)) return false;
        var stammer = StammerFragment.Match(result);
        return stammer.Success && char.ToUpperInvariant(stammer.Groups[1].Value[0])
            == char.ToUpperInvariant(stammer.Groups[2].Value[0]);
    }

    // A damaged opening word or a tiny edit inside the reply can leave
    // nearly all of an English sentence untranslated. Count a shared
    // prefix and suffix only once. Do not compare controls or titles.
    private static bool CopiedDialogueTail(string source, string translation)
    {
        static bool Plain(string text)
        {
            if (text.Length < 60 || !char.IsAsciiLetterUpper(text[0])) return false;
            var sentence = text.TrimEnd('-', '—', '–');
            return sentence[^1] is '.' or '?' or '!'
                && text.AsSpan().IndexOfAny("\"“”‘「」『』") < 0 && EnglishProse(text,11,10,0);
        }
        if (source == translation || !Plain(source) || !Plain(translation)) return false;
        var left = EnglishWord.Matches(source);
        var right = EnglishWord.Matches(translation);
        int n = Math.Min(left.Count,right.Count), i = 0, j = 0, letters = 0;
        if (Math.Abs(left.Count-right.Count) > 2) return false;
        while (i < n && left[i].Value == right[i].Value)
            letters += left[i++].Value.Count(char.IsAsciiLetter);
        while (j < n-i && left[left.Count-1-j].Value == right[right.Count-1-j].Value)
        {
            letters += left[left.Count-1-j].Value.Count(char.IsAsciiLetter);
            j++;
        }
        if (i+j < 10 || letters < 40 || Math.Max(left.Count,right.Count)-i-j > 2) return false;
        // Without evidence from several function words, require an
        // unchanged lowercase tail and a single changed opening word.
        if (i == 0 && j == left.Count-1 && j == right.Count-1)
            return !source.AsSpan(left[1].Index).ContainsAnyInRange('A','Z');
        return i >= 3 && j >= 3 && EnglishProse(source,12,10,3) && EnglishProse(translation,11,10,2);
    }

    // Short English paraphrases alone can be intentional. Require multiple
    // independent prose matches within one chapter of machine drafts. The
    // caller preserves blank slots for choices, missing lines and user edits.
    internal static IEnumerable<string> EnglishDraftCluster(IReadOnlyList<(string Source, string Target)> lines)
    {
        const int radius = 48, required = 5;
        var candidates = new List<(int Index,string Key)>();
        var echoes = new List<(int Index,string Key)>();
        for (int i = 0; i < lines.Count; i++)
        {
            var (source,target) = lines[i];
            if (source.Length is < 14 or > 1200 || target.Length is < 14 or > 2400
                || target.AsSpan().ContainsAnyInRange('\u3400','\u9fff')) continue;
            if (MediumEcho(source,target) is { } key) echoes.Add((i,key));
            if (source.Length < 40 || target.Length < 30 || !Candidate(source) || !Candidate(target)) continue;
            var a = Words(source);
            var b = Words(target);
            int longer = Math.Max(a.Count,b.Count);
            a.IntersectWith(b);
            if (a.Count >= 6 && a.Count * 2 >= longer && a.Count(w => w.Length >= 4) >= 3
                && RenPyTextProtector.HasSameRenPyControls(source,target)) candidates.Add((i,source));
        }
        // A shorter echo must have four other strong matches of its own.
        // A hit from the original rule is not evidence for this one or vice versa.
        foreach (int i in Dense(candidates).Union(Dense(echoes))) yield return lines[i].Source;

        static IEnumerable<int> Dense(List<(int Index,string Key)> matches)
        {
            if (matches.Count < required) yield break;
            int first = 0;
            foreach (var (i,_) in matches)
            {
                while (matches[first].Index < i-radius) first++;
                var nearby = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int j = first; j < matches.Count && matches[j].Index <= i+radius; j++)
                {
                    nearby.Add(matches[j].Key);
                    if (nearby.Count < required) continue;
                    yield return i;
                    break;
                }
            }
        }

        static HashSet<string> Words(string text) =>
            EnglishWord.Matches(text).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static bool Candidate(string text)
        {
            if (text.AsSpan().IndexOfAny("\"“”‘「」『』") >= 0 || text.AsSpan().IndexOfAny(".?!") < 0
                || text.Contains("://",StringComparison.Ordinal) || text.Contains("www.",StringComparison.OrdinalIgnoreCase)
                || text.Contains("English",StringComparison.OrdinalIgnoreCase)) return false;
            // A colon or a number can appear inside dialogue. Do not treat URLs,
            // control names or numbers as shared English words.
            string plain = text;
            if (text.Contains(':') || text.Any(char.IsAsciiDigit))
                plain = new string(text.Select(c => c == ':' || char.IsAsciiDigit(c) ? ' ' : c).ToArray());
            return EnglishProse(plain,7,6,1);
        }
    }

    // A medium reply or interrupted line can be nearly identical on both
    // sides. Require prose, strong lexical overlap and some preserved order.
    // Punctuation variants of the same prompt count as one neighbour.
    private static string? MediumEcho(string source,string target)
    {
        if (!Plain(source) || !Plain(target)) return null;
        var a = Tokens(source);
        var b = Tokens(target);
        var shared = a.ToHashSet();
        var right = b.ToHashSet();
        int longer = Math.Max(shared.Count,right.Count);
        shared.IntersectWith(right);
        if (shared.Count < 4 || 4*shared.Count < 3*longer || shared.Count(w=>w.Length >= 4) < 2
            || a.Zip(a.Skip(1)).Intersect(b.Zip(b.Skip(1))).Take(2).Count() < 2) return null;
        return string.Join(' ',a);

        static string[] Tokens(string text) => EnglishWord.Matches(text)
            .Select(m=>m.Value.Replace('’','\'').ToLowerInvariant()).ToArray();

        static bool Plain(string text)
        {
            if (text.Length > 240 || !char.IsAsciiLetterUpper(text[0])
                || text[^1] is not ('.' or '!' or '?' or '…' or '-' or '—' or '–')
                || !EnglishProse(text,4,4,1) || QuotationCue.IsMatch(text)) return false;
            for (int i = 1; i < text.Length; i++)
            {
                char c = text[i];
                if (c is '\'' or '’')
                {
                    if (!char.IsAsciiLetter(text[i-1]) || !char.IsAsciiLetter(text[i+1])) return false;
                }
                else if (char.IsAsciiLetterUpper(c))
                {
                    if (c == 'I' && text[i-1] == ' ' && !char.IsAsciiLetter(text[i+1])) continue;
                    var before = text.AsSpan(0,i).TrimEnd();
                    if (before[^1] is not ('.' or '!' or '?')) return false;
                }
                else if (!char.IsAsciiLetterLower(c) && c is not (' ' or ',' or '.' or '!' or '?' or '…' or '-' or '—' or '–'))
                    return false;
            }
            return true;
        }
    }

    private static readonly Regex QuotationCue = new(
        @"\b(?:english|language|lyrics?|song|music|translation|translated|subtitles?|quote|quoting|poem|poetry|french|spanish|german|japanese|chinese|latin|password|copyright)\b",
        ProseOptions | RegexOptions.IgnoreCase);

    private static string VisibleProse(string text)
    {
        if (text.AsSpan().IndexOfAny('[', '{', '%') >= 0)
            text = RenPyTextProtector.Protect(text, renPySyntax: true).Text;
        return NonProse.Replace(text, " ");
    }

    private const RegexOptions ProseOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex EnglishWord = new(@"[A-Za-z]+(?:['’][A-Za-z]+)?", ProseOptions);
    private static readonly Regex StammerFragment = new(
        @"^[-— ]*([A-Za-z])[-—]([A-Za-z])[a-z]{1,8} [a-z]{1,5}(?:\.{3}|…)$", ProseOptions);
    private static readonly Regex NonNarrative = new(
        @"[a-z]\.[a-z]|\b(?:main menu|new game|save game|load game|quit game)\b" +
        @"|\b(?:are you sure|do you want|would you like)\b.*\b(?:quit|exit|overwrite|delete|save|load|restart|continue|skip|resume)\b",
        ProseOptions | RegexOptions.IgnoreCase);

    private static bool EnglishProse(string text, int requiredWords, int distinctWords, int functionWords)
    {
        if (text.Length < requiredWords * 2 || text.Any(c => !char.IsAsciiLetter(c) && !char.IsWhiteSpace(c)
                && c is not ('.' or ',' or '!' or '?' or '…' or '-' or '—' or '–' or ';' or '(' or ')'
                    or '\'' or '"' or '‘' or '’' or '“' or '”' or '。' or '，' or '！' or '？'))
            || NonNarrative.IsMatch(text)) return false;
        int count = 0, capitals = 0, common = 0;
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var match in EnglishWord.EnumerateMatches(text))
        {
            var word = text.AsSpan(match.Index, match.Length);
            if (word.Length > 1 && char.IsAsciiLetterUpper(word[0]))
            {
                var before = text.AsSpan(0, match.Index).TrimEnd();
                if (!before.IsEmpty && before[^1] is not ('.' or '?' or '!' or '…')
                    && ++capitals > 2) return false;
            }
            count++;
            var lower = word.ToString().ToLowerInvariant();
            if (lower is "press" or "hold" or "tap" or "click" or "key" or "keys" or "keyboard"
                or "hotkey" or "hotkeys" or "shortcut" or "shortcuts" or "button" or "buttons"
                or "binding" or "bindings" or "controller" or "mouse" or "ctrl" or "shift" or "alt"
                or "backspace" or "gamepad" or "settings" or "copyright" or "trademark" or "studios"
                or "entertainment" or "inc" or "llc" or "ltd") return false;
            if (words.Add(lower) && lower is "the" or "you" or "she" or "he" or "they" or "we"
                or "it" or "her" or "his" or "him" or "your" or "their" or "my" or "our" or "this"
                or "that" or "and" or "to" or "in" or "at" or "but" or "or" or "with" or "for"
                or "are" or "is" or "was" or "were" or "be" or "have" or "has" or "had" or "will"
                or "would" or "did" or "can" or "could" or "from" or "when" or "if") common++;
        }
        return count >= requiredWords && words.Count >= distinctWords && common >= functionWords;
    }

    private static readonly Regex KoreanPhrase = new(@"[가-힣]+(?:[ \t]+[가-힣]+){2,}", ProseOptions);

    // A missing space after 및 can make a list look like two names.
    // Require a matching English conjunction in visible UI text.
    private static readonly Regex KoreanList = new(
        @"(?:^|[^가-힣])및([가-힣]+)[ \t]+([가-힣]+)", ProseOptions);
    private static readonly Regex EnglishAnd = new(@"\band\b", ProseOptions | RegexOptions.IgnoreCase);

    private static bool HasMixedKoreanClause(string source, string translation, string kind)
    {
        // A short Korean name or a list of proper nouns is not a clause.
        // Require newly introduced contiguous prose with a grammatical cue.
        var visible = VisibleProse(translation);
        if (!visible.AsSpan().ContainsAnyInRange('\u3400', '\u9fff')
            || visible.AsSpan().IndexOfAny("\"“”‘’「」『』") >= 0) return false;
        if (kind is "ui" or "menu" && visible.Contains('및') && EnglishAnd.IsMatch(VisibleProse(source)))
        {
            foreach (Match list in KoreanList.Matches(visible))
                if (list.Groups[1].Length + list.Groups[2].Length >= 5) return true;
        }
        foreach (Match phrase in KoreanPhrase.Matches(visible))
        {
            var words = phrase.Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Sum(word => word.Length) < 6) continue;
            if (words.Any(word => word is "및" or "그리고" or "또는" or "하지만" or "그래서" or "그러나"
                    or "또한" or "혹은" or "그런데" or "그래도")
                || words[^1].EndsWith("습니다", StringComparison.Ordinal)
                || words[^1].EndsWith("입니다", StringComparison.Ordinal)
                || words[^1].EndsWith("하세요", StringComparison.Ordinal)
                || words[^1].EndsWith("합니다", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    internal static bool HasUnexpectedKoreanText(
        string sourceText, string translatedText, string targetLanguage, string? kind = null)
    {
        if (IsKorean(targetLanguage) || !ContainsHangul(translatedText)) return false;
        var translated = Inspect(translatedText);
        if (translated.Hangul == 0) return false;
        // Short character names are intentional glossary entries. Do not make
        // Hangul spelling of a person's name unusable in another language.
        if (string.Equals(kind?.Trim(), "name", StringComparison.OrdinalIgnoreCase)
            && translated.Hangul <= 12 && translated.Other == 0 && translated.HangulRuns <= 3)
            return false;

        var source = Inspect(sourceText);
        // Even a one-syllable answer (e.g. 네) is untranslated when the entire
        // source and result differ only in whitespace, punctuation or tags.
        if (translated.Other == 0 && source.Hangul > 0 && source.Other == 0
            && source.Letters == translated.Letters)
            return true;

        if (translated.Hangul >= 4 && translated.Other == 0) return true;
        // A few preserved syllables inside otherwise translated prose may be
        // a proper name or term. Reject substantial Korean sentences instead.
        return translated.Hangul >= 8
            && (translated.Hangul * 5 >= (long)(translated.Hangul + translated.Other) * 2
                || translated.HangulRuns >= 3);
    }

    internal static string ResolveSourceLanguage(
        string declaredSourceLanguage, string text, string? kind = null)
    {
        // An English UI may expose untranslated Cyrillic labels. Detect this
        // entry at the provider rather than asserting that it is English or
        // relabelling other entries. Cyrillic alone does not identify Russian.
        if (declaredSourceLanguage.Trim().Replace('_', '-').Split('-', 2)[0]
                .Equals("en", StringComparison.OrdinalIgnoreCase)
            && text.Any(value => value is >= '\u0400' and <= '\u052f')
            && NonProse.Replace(text, " ").Any(value => value is >= '\u0400' and <= '\u052f'))
            return "auto";
        if (IsKorean(declaredSourceLanguage)
            || string.Equals(declaredSourceLanguage.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
            || !ContainsHangul(text))
            return declaredSourceLanguage;
        var visible = Inspect(text);
        if (visible.Hangul == 0) return declaredSourceLanguage;
        if (visible.Other == 0) return "ko";
        // Detection is local to this entry. Mixed English/Korean prose asks the
        // machine API to detect that entry, never re-labels an entire batch.
        return visible.Hangul >= 4 ? "auto" : declaredSourceLanguage;
    }

    private static bool IsKorean(string language) =>
        language.Trim().Replace('_', '-').Split('-', 2)[0].Equals("ko", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsHangul(string text)
    {
        foreach (var character in text)
            if (IsHangul(character)) return true;
        return false;
    }

    private static bool IsHangul(int value) => value is >= 0xAC00 and <= 0xD7A3 or >= 0x1100 and <= 0x11FF
        or >= 0x3130 and <= 0x318F or >= 0xA960 and <= 0xA97F
        or >= 0xD7B0 and <= 0xD7FF or >= 0xFFA0 and <= 0xFFDC;

    private readonly record struct ScriptText(string Letters, int Hangul, int Other, int HangulRuns);

    private static ScriptText Inspect(string text)
    {
        var visible = NonProse.Replace(text, " ");
        // Enumerating runes first also makes malformed UTF-16 safe to normalize.
        var valid = new StringBuilder(visible.Length);
        foreach (var rune in visible.EnumerateRunes()) valid.Append(rune.ToString());
        visible = valid.ToString().Normalize(NormalizationForm.FormC);
        var letters = new StringBuilder(visible.Length);
        var hangul = 0;
        var other = 0;
        var runs = 0;
        var previousHangul = false;
        foreach (var rune in visible.EnumerateRunes())
        {
            var korean = IsHangul(rune.Value);
            if (korean)
            {
                hangul++;
                if (!previousHangul) runs++;
                letters.Append(rune.ToString());
            }
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter
                or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter)
            {
                other++;
                letters.Append(rune.ToString());
            }
            previousHangul = korean;
        }
        return new(letters.ToString(), hangul, other, runs);
    }
}
