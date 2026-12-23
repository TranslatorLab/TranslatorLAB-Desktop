using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    // These are rejection checks, never substitutions. The caller can retry a
    // generated sentence, but must not "repair" uncertain prose or a human edit.
    internal static bool HasDefiniteDraftError(string sourceLanguage, string targetLanguage,
        string kind, string source, string translation, string? previous = null)
    {
        if (sourceLanguage is "en" or "auto" && targetLanguage is "zh-CN" or "zh-TW"
            && kind is "dialogue" or "menu" or "ui" && source is { Length: >= 40 and <= 1200 }
            && translation is { Length: > 0 } && IsLostSentence(source, translation)) return true;
        if (sourceLanguage is "en" or "auto" && targetLanguage is "zh-CN" or "zh-TW"
            && kind is "dialogue" or "menu" && source is { Length: >= 16 and <= 1200 }
            && translation is { Length: >= 48 } && HasRunawayPhrase(source, translation)) return true;
        if (sourceLanguage is not ("auto" or "en") || kind is not ("dialogue" or "menu")
            || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translation)
            || source.Length > 1200 || translation.Length > 2400) return false;
        switch (targetLanguage)
        {
            case "zh-CN" or "zh-TW":
                // "Forget it ever happened" is different from "pretend it never
                // happened". Leave idiomatic 当作/就当/仿佛 and negative sources alone.
                if (source.Contains("ever happened", StringComparison.OrdinalIgnoreCase)
                    && ForgetEvent.IsMatch(source) && ReversedEvent.IsMatch(translation)) return true;
                if (!source.Contains('[') || !translation.Contains(']')) return false;
                var action = SubjectAction.Match(source);
                if (!action.Success) return false;
                var duplicate = DuplicatedSubject.Match(translation);
                return duplicate.Success && action.Groups[1].Value == duplicate.Groups[1].Value;
            case "fr":
                return translation.Contains("après avoir", StringComparison.OrdinalIgnoreCase)
                    && AfterAction.IsMatch(source) && (WrongFrenchParticiple.IsMatch(translation)
                        || Struggle.IsMatch(source) && WrongStruggle.IsMatch(translation));
            case "es":
                // Spanish indirect-object pronouns encode a recipient even
                // without an explicit noun. Only flag self-contained clauses
                // with no recipient in the source, never "send you ...".
                if (UnaddressedMessage.IsMatch(source) && AddedRecipient.IsMatch(translation)) return true;
                if (translation.Contains("en cuanto", StringComparison.OrdinalIgnoreCase)
                    || translation.Contains("tan pronto como", StringComparison.OrdinalIgnoreCase))
                {
                    var clause = FutureArrival.Match(source);
                    if (clause.Success)
                        return clause.Groups[1].Value.Equals("arrive", StringComparison.OrdinalIgnoreCase)
                            ? SpanishArrives.IsMatch(translation) : SpanishReturns.IsMatch(translation);
                }
                return IsAgeAnswer(source, translation, out var explicitAge)
                    && (explicitAge || previous is { Length: > 0 and <= 2048 } && AgeQuestion.IsMatch(previous));
            default:
                return false;
        }
    }

    // A stammer can leave just its initial. Restrict rejection to a single
    // Latin letter for clearly sentence-like English. Preserve short labels,
    // bindings, markup, identifiers, and title case even in menu/UI entries.
    private static bool IsLostSentence(string source, string translation)
    {
        var value = translation.AsSpan().Trim();
        if (value.Length != 1 || !char.IsAsciiLetter(value[0])) return false;
        var text = source.Trim().TrimEnd('"', '\'', '”', '’');
        if (text.Length < 40 || text[^1] is not ('.' or '?' or '!' or '…')
            || text.Any(c => !char.IsAsciiLetter(c) && c is not (' ' or '.' or ',' or '!' or '?' or '…'
                or '-' or '—' or '–' or '\'' or '"' or '‘' or '’' or '“' or '”'))
            || !EnglishProse.IsMatch(text) || KeyInstruction.IsMatch(text)) return false;
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int capitals = 0;
        foreach (Match word in ProseWord.Matches(text))
        {
            if (word.Length == 1)
            {
                // "Use P to ..." may itself describe the intended binding.
                // Keep P-please eligible: the leading P is not a key name.
                if (char.ToUpperInvariant(word.Value[0]) == char.ToUpperInvariant(value[0])
                    && (word.Index + 1 == text.Length || text[word.Index+1] != '-')) return false;
                continue;
            }
            if (char.IsAsciiLetterUpper(word.Value[0]) && ++capitals > 2) return false;
            words.Add(word.Value);
        }
        return words.Count >= 7;
    }

    private static readonly Regex ProseWord = DraftPattern(@"\b[a-z]+\b");
    private static readonly Regex EnglishProse = DraftPattern(
        @"\b(?:the|this|that|these|those|your?|she|his|her|they|their|our|my|we|he|there|what|where|why|how)\b");
    private static readonly Regex KeyInstruction = DraftPattern(
        @"\b(?:press|hold|tap|click|type|enter|key(?:s|board)?|hotkeys?|shortcuts?|buttons?|letter|bind(?:ing)?|controller|mouse|ctrl|shift|alt)\b");

    // Reject runaway Chinese phrases in prose, not stutters, sound effects
    // or intentionally sustained punctuation. Avoid backtracking on cache data.
    private static bool HasRunawayPhrase(string source, string translation)
    {
        if (source.Count(char.IsWhiteSpace) < 3) return false;
        var s = translation.AsSpan(0, Math.Min(translation.Length, 4096));
        for (int width = 2; width <= 10; width++)
        {
            int run = 0;
            for (int i = width; i < s.Length; i++)
            {
                run = s[i] is >= '\u3400' and <= '\u9fff' && s[i] == s[i - width] ? run + 1 : 0;
                if (run < Math.Max(36, 11 * width)) continue;
                var phrase = s.Slice(i - width + 1, width);
                if (phrase.IndexOfAnyExcept(phrase[0]) >= 0 && !source.AsSpan().Contains(phrase, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static Regex DraftPattern(string pattern) => new(pattern,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex ForgetEvent = DraftPattern(
        @"\bforget (?:that )?(?:this|that|it|this incident|any of this) ever happened\b");
    private static readonly Regex ReversedEvent = DraftPattern(
        @"忘[记記掉了]?(?:这件事|這件事|这事|這事|这一切|這一切|它)?(?:从未|從未|从来没|從來沒|从来没有|從來沒有)[发發]生");
    // A split fragment can produce "[name] 她做了…" by inventing a second subject.
    // Require an explicit English action on the very same variable. Exclude
    // possessives, vocatives, a quoted pronoun, and ambiguous topic constructions.
    private static readonly Regex SubjectAction = DraftPattern(
        @"(?:^|[,.;!?]\s+)(\[[a-z_][a-z_0-9]{0,39}\]) (?:[a-z]{2,22}ed|took|went|ran|said|saw|sat|stood|held|gave|got|left|came|shook)\b");
    private static readonly Regex DuplicatedSubject = DraftPattern(
        @"(?:^|[，。；！？,])\s*(\[[a-z_][a-z_0-9]{0,39}\])\s+[她他](?:走|说|說|站|看|转|轉|拿|摇|搖|挺|笑|点|點|坐|跑|离开|離開|抬|放|推|伸|回|低|退)");
    private static readonly Regex AfterAction = DraftPattern(@"\bafter\s+[a-z]+ing\b");
    private static readonly Regex WrongFrenchParticiple = DraftPattern(
        @"\baprès avoir (?:un peu |beaucoup |longtemps |enfin )?(?:[a-zàâçéèêîôùû]+eé|lut|prit|fit|eut|reçut|comprit|écrivit|voulut|réussit|choisit|apprit|attendit|finit|vit|entendit|mit|trouva|essaya)\b");
    // "luté" (sealed) and "lutiné" (teased) exist in French, but neither
    // expresses a struggle. Do not reject the words outside that source sense.
    private static readonly Regex Struggle = DraftPattern(@"\bafter (?:struggling|fighting|wrestling)\b");
    private static readonly Regex WrongStruggle = DraftPattern(
        @"\baprès avoir (?:un peu |beaucoup |longtemps |enfin )?lut(?:in)?é\b");
    private static readonly Regex FutureArrival = DraftPattern(
        @"\bI(?:['’]ll| will) [^.!?\r\n]*\b(?:as soon as|when|once) I (arrive|return|get back)\b");
    private static readonly Regex SpanishArrives = DraftPattern(@"\b(?:en cuanto|tan pronto como) (?:yo )?llega\b");
    private static readonly Regex SpanishReturns = DraftPattern(@"\b(?:en cuanto|tan pronto como) (?:yo )?(?:vuelve|regresa)\b");

    private static readonly Regex StatedAge = DraftPattern(
        @"^I(?:['’]m| am) ([1-9][0-9]?|1[01][0-9])( years? old)?[.!]?$");
    private static readonly Regex SoyNumber = DraftPattern(@"^soy ([0-9]{1,3})[.!]?$");
    private static readonly Regex AgeQuestion = DraftPattern(@"\b(?:how old are you|what(?:['’]s| is) your age)\s*\?\s*$");
    private static readonly Regex UnaddressedMessage = DraftPattern(
        @"^I(?:['’]ll| will) (?:send|forward|write|post|mail) (?:an?|the) (?:e-?mail|message|letter|note|photo|picture|text|file|document|report|postcard|reply)(?: (?:when|once|as soon as|after|before) I (?:arrive|return|get back|get home|finish|wake up)(?: (?:at|in) (?:the )?[\p{L} -]+)?)?[.!]?$");
    private static readonly Regex AddedRecipient = DraftPattern(
        @"\b(?:me|te|le|les|nos|os) (?:enviaré|mandaré|escribiré|reenviaré|remitiré|mando|envío|escribo) (?:un|una|el|la) (?:mensaje|carta|archivo|correo|documento|informe|postal|nota|respuesta|foto|imagen)\b");

    private static bool IsAgeAnswer(string source, string translation, out bool explicitAge)
    {
        explicitAge = false;
        if (source.Length > 24 || !translation.StartsWith("soy ", StringComparison.OrdinalIgnoreCase)) return false;
        var age = StatedAge.Match(source);
        if (!age.Success || age.Groups[1].Value != SoyNumber.Match(translation).Groups[1].Value) return false;
        explicitAge = age.Groups[2].Success;
        return true;
    }

    // A bare number may be a jersey or seat number. Only consult old script
    // locations for this exact candidate, never to supply translation history.
    private static bool HasCachedDraftError(string[] parts, string? value, CacheDocument? document)
    {
        if (parts.Length is not (4 or 5) || string.IsNullOrWhiteSpace(value)) return false;
        if (HasDefiniteDraftError(parts[0], parts[1], parts[2], parts[^1], value)) return true;
        if (document == null || parts[1] != "es" || !IsAgeAnswer(parts[^1], value, out _)
            || !TryScriptLine(parts, out var line)) return false;
        var questions = document.AgeQuestions.Value;
        return questions.Contains(line with { Number = line.Number - 1 })
            || questions.Contains(line with { Number = line.Number - 2 });
    }

    private readonly record struct ScriptLine(string Source, string Layer, string File, int Number);
    private static bool TryScriptLine(string[] parts, out ScriptLine line)
    {
        line = default;
        if (parts.Length != 5 || parts[0] is not ("auto" or "en") || parts[1] != "es" || parts[2] != "dialogue"
            || !RenPyNativeLanguageContext.TryRead(parts[3], out var layer, out var location)
            || !location.StartsWith("renpy:", StringComparison.Ordinal) || !location.EndsWith("#say", StringComparison.Ordinal)) return false;
        var fields = location.Split(':');
        if (fields.Length != 6 || fields[1] != fields[3] || !fields[1].EndsWith(".rpy", StringComparison.Ordinal)
            || !int.TryParse(fields[2], out var number) || number < 1) return false;
        line = new(parts[0], layer, fields[1], number);
        return true;
    }

    private static HashSet<ScriptLine> FindAgeQuestions(IEnumerable<string> keys)
    {
        var result = new HashSet<ScriptLine>();
        foreach (var key in keys)
        {
            if (!key.EndsWith('?')) continue;
            var parts = key.Split('\u001e');
            if (parts[^1].Length <= 400 && AgeQuestion.IsMatch(parts[^1]) && TryScriptLine(parts, out var line))
                result.Add(line);
        }
        return result;
    }
}
