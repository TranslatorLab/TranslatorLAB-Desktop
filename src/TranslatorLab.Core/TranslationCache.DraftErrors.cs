using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    // These are rejection checks, never substitutions. The caller can retry a
    // generated sentence, but must not "repair" uncertain prose or a human edit.
    internal static bool HasDefiniteDraftError(string sourceLanguage, string targetLanguage,
        string kind, string source, string translation, string? previous = null)
    {
        if (DisplayWebAddress.Changed(source, translation) && !(kind == "ui" && DisplayWebAddress.IsHostLabel(source, translation))
            || IsEmptyDialogueDraft(sourceLanguage, targetLanguage, kind, source, translation)
            || IsMissingProseDraft(sourceLanguage, targetLanguage, kind, source, translation)) return true;
        // Count only new replacement characters. Some sources already carry
        // one and preserving it is not evidence of a damaged model response.
        if (translation.Contains('\uFFFD')
            && translation.AsSpan().Count('\uFFFD') > source.AsSpan().Count('\uFFFD')) return true;
        if (TargetLanguageValidation.HasUnexpectedDraftLanguage(
                sourceLanguage, targetLanguage, kind, source, translation)) return true;
        if (sourceLanguage is "auto" or "en" && targetLanguage is "zh-CN" or "zh-TW"
            && (kind is "dialogue" or "menu" && ChapterRowLeak.IsLeak(source, translation)
                || kind is "dialogue" or "menu" or "text" or "ui" or "script" or "description" or "other"
                   && HasInstructionEcho(source,translation)
                || kind == "dialogue" && (HasSplicedDialogue(source,translation)
                    || HasImitationSlot(source,translation)))) return true;
        // Keep current publication, inherited rows and backed-up draft
        // repairs aligned. Human edits may intentionally retain a spelling.
        if (sourceLanguage is "auto" or "en" && targetLanguage is "zh-CN" or "zh-TW"
            && kind is "ui" or "menu" && source.Length is >= 5 and <= 1200 && translation.Length is >0 and <=2400
            && MissingChineseLabel(source,translation)) return true;
        if (kind == "name" && SpeakerNamePolicy.ChineseTarget(sourceLanguage, targetLanguage))
            return SpeakerNamePolicy.IsUntranslated(source, translation, targetLanguage);
        if (sourceLanguage is "en" or "auto" && targetLanguage is "zh-CN" or "zh-TW"
            && kind == "dialogue" && source is { Length: >= 11 and <= 1200 }
            && translation is { Length: > 0 and <= 2400 }
            && (translation.AsSpan().IndexOfAny('［','【','[') >= 0
                    && DisguisedMask.IsMatch(translation) && !DisguisedMask.IsMatch(source)
                || source.Contains('[') && translation.Contains('V') && BareMask.IsMatch(translation)
                    && !BareMask.IsMatch(source)
                || IsOrphanParenthesis(source,translation)
                || IsTruncatedStammer(source,translation)
                || CopiedHesitantQuestion(source,translation)
                || source.Length >= 20 && translation.Length >= 12 && IsEnglishEcho(source,translation))) return true;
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
                if (kind == "menu" && CopiedChoiceAction(source, translation)) return true;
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

    // Multi-word questions/clauses on a menu cannot be satisfied by a
    // reordered Latin sentence. Keep names, shortcuts and brand labels legal.
    private static readonly Regex LabelClause = new(
        @"\b(?:what|where|when|which|whose|why|how|o\s+que|não|você|como|onde|quem)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex LabelWord = new(@"[a-zA-ZÀ-ÖØ-öø-ÿ]+",RegexOptions.NonBacktracking);

    private static bool MissingChineseLabel(string source,string translated)
    {
        if (translated.Any(c=>c is >= '\u3400' and <= '\u9fff') || !LabelClause.IsMatch(source)) return false;
        var label=RenPyBaseLanguageProbe.Visible(source);
        return LabelClause.IsMatch(label) && LabelWord.Matches(label).Count>=3
            && LabelWord.Matches(RenPyBaseLanguageProbe.Visible(translated)).Count>=2;
    }

    private static readonly Regex BareMask = DraftPattern(@"(?:^|[^a-z0-9])v[0-9]{3,7}(?:$|[^a-z0-9])");
    private static readonly Regex DisguisedMask = DraftPattern(
        @"(?:［|【|\[)\s*[vＶｖ][0-9０-９]{3,7}\s*(?:］|】|\])");

    private static bool ProseOnly(string text) => text.All(c => char.IsAsciiLetter(c) || char.IsWhiteSpace(c)
        || c is '.' or ',' or '!' or '?' or '…' or '。' or '，' or '！' or '？' or '、'
            or '-' or '—' or '–' or '\'' or '"' or '‘' or '’' or '“' or '”');

    // A copied question can be shorter than an English clause. Require
    // a repeated initial AND a paused interrogative or a subject and verb.
    // Preserve plain sounds, acronyms, names and markup.
    private static readonly Regex HesitantQuestion = new(
        @"\A(?:-[A-Za-z][a-z]{2,11}-(?:\.{3}|…+) +)?([A-Za-z])-"
        + @"((?:[Ww](?:ho|hat|hen|here|hy|hich)|[Hh]ow)(?:\.{3}|…+)"
        + @"|(?:[Dd](?:id|o|oes)|[Cc](?:an|ould)|[Ww](?:ill|ould|as|ere)|[Ss]hould|[Aa](?:re|m)|[Ii]s|[Hh]a(?:ve|s))"
        + @" (?:I|you|he|she|it|we|they)(?: [a-z]+){1,4}(?:\.{3}|…+)?)\?{1,3}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool CopiedHesitantQuestion(string source, string translation)
    {
        if (source.Length > 80 || source[^1] != '?' || source != translation
            || !source.Contains('-')) return false;
        var question = HesitantQuestion.Match(source);
        return question.Success && char.ToUpperInvariant(question.Groups[1].Value[0])
            == char.ToUpperInvariant(question.Groups[2].Value[0]);
    }

    // E.g. "T-the ..." collapsed to "T--". Do not infer omissions from
    // a short utterance or a repeated vocalization. Keep controls out of it.
    private static bool IsTruncatedStammer(string source, string translation)
    {
        var value = translation.AsSpan().Trim();
        if (value.Length is < 1 or > 7 || !char.IsAsciiLetter(value[0])) return false;
        int i = 1;
        while (i < value.Length && i <= 3 && value[i] is '-' or '–' or '—') i++;
        if (i < value.Length && value[i..] is not ("..." or "…" or "……")) return false;
        var text = source.Trim();
        if (text.Length < 11 || text[1] != '-' || !(char.IsAsciiLetter(text[3])
                || text[2] is 'I' or 'i' && text[3]==' ')
            || char.ToUpperInvariant(text[0]) != char.ToUpperInvariant(text[2])
            || char.ToUpperInvariant(text[0]) != char.ToUpperInvariant(value[0])
            || !ProseOnly(text) || !(EnglishProse.IsMatch(text) || EchoClause.IsMatch(text)) || EchoBinding.IsMatch(text)
            || EchoNonDialogue.IsMatch(text) || EchoPrompt.IsMatch(text)) return false;
        var words = ProseWord.Matches(text,2);
        return words.Count >= 5 && words.Select(w => w.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 4
            && words.Count(w => w.Length > 1 && char.IsAsciiLetterUpper(w.Value[0])) <= 2;
    }

    // Machine drafts only. Ignore styling, but never turn an identifier,
    // speaker or keyboard shortcut into a player action.
    private static bool CopiedChoiceAction(string source, string translation)
    {
        static string Action(string text)
        {
            int paren = text.AsSpan().IndexOfAny('(', '（');
            if (paren >= 0) text = text[..paren];
            if (text.Contains('{')) text = ChoiceStyle.Replace(text, "");
            return text.Trim(' ','.','!','?','…');
        }
        var action = Action(source);
        return action.ToLowerInvariant() is "yes" or "no" or "agree" or "refuse" or "accept" or "decline"
            or "wait" or "leave" or "go back" or "stay" or "continue" or "cancel" or "ask" or "skip"
            or "do nothing" or "try again" && action.Equals(Action(translation),StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex ChoiceStyle = new(@"\{/?(?:color|size|b|i|u)(?:=[^{}\r\n]{1,64})?\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // A full English clause copied into Chinese dialogue can pass both the
    // control check and a length minimum. Require positive sentence evidence,
    // not just Latin text. Ignore only markup, case and prose punctuation.
    private static bool IsEnglishEcho(string source, string translation)
    {
        if (translation.AsSpan().ContainsAnyInRange('\u3400','\u9fff')
            && !source.AsSpan().ContainsAnyInRange('\u3400','\u9fff')) return false;

        static string Visible(string text)
        {
            if (text.AsSpan().IndexOfAny('[','{') < 0) return text;
            var masked = RenPyTextProtector.Protect(text, renPySyntax:true);
            var visible = masked.Text;
            foreach (var key in masked.Tokens.Keys)
                visible = visible.Replace(key, " ", StringComparison.Ordinal);
            return visible;
        }
        static string Letters(string text) => string.Concat(text.Where(char.IsAsciiLetter));
        if (!RenPyTextProtector.HasSameRenPyControls(source,translation)) return false;
        var text = Visible(source).Trim().TrimEnd('"','\'','”','’');
        if (text.Length < 20 || !ProseOnly(text) || EchoBinding.IsMatch(text)
            || EchoNonDialogue.IsMatch(text) || EchoPrompt.IsMatch(text) || !EchoClause.IsMatch(text)) return false;
        var output = Visible(translation);
        if (!ProseOnly(output)) return false;
        var letters = Letters(text);
        if (letters.Length < 15 || !letters.Equals(Letters(output),StringComparison.OrdinalIgnoreCase)) return false;
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int capitals = 0;
        foreach (Match word in ProseWord.Matches(text))
        {
            if (word.Length < 2) continue;
            if (char.IsAsciiLetterUpper(word.Value[0]))
            {
                int j=word.Index-1;
                while (j>=0 && char.IsWhiteSpace(text[j])) j--;
                bool sentenceInitial=text.Length>=90 && j>=0 && j<word.Index-1 && text[j] is '.' or '!' or '?';
                if (!sentenceInitial && ++capitals>2) return false;
            }
            words.Add(word.Value);
        }
        return words.Count >= 4 && (words.Count >= 7 && letters.Length >= 30
            || text[^1] is '.' or '?' or '!' or '…' or '。' or '？' or '！');
    }

    private static readonly Regex EchoClause = DraftPattern(
        @"\b(?:i|you|we|she|he|it|they)(?:['’](?:ll|ve|re|m|d|s)|\s+(?:am|are|is|was|were|have|has|had|can|could|will|would|should|did|do|say|said|mean|want|know|think|need|see|feel|remember|[a-z]{3,}ed))\b" +
        @"|\b(?:(?:did|do|does|could|would|should|are|is|have|has|were|was)(?:n['’]t)?|can|will|(?:ca|wo)n['’]t)\s+(?:i|you|we|she|he|it|they)\b");
    private static readonly Regex EchoBinding = DraftPattern(
        @"\b(?:keys?|keyboard|hotkeys?|shortcuts?|buttons?|bindings?|controller|mouse|ctrl|alt|backspace|gamepad)\b" +
        @"|\b(?:press|hold|tap|click|type|use)\s+(?:the\s+)?(?:[a-z]|enter|return|space|shift|tab|escape)\b");
    private static readonly Regex EchoNonDialogue = DraftPattern(
        @"[a-z]\.[a-z]|\b(?:trademark|copyright|studios|entertainment|inc|ltd|llc|gamepad|settings|main menu|new game|save game|load game|quit game)\b");
    private static readonly Regex EchoPrompt = DraftPattern(
        @"\b(?:are you sure|do you want|would you like)\b.*\b(?:quit|exit|overwrite|delete|save|load|restart|continue|skip|resume)\b");

    // A model can emit just the opening of an aside and then advance to
    // the next numbered row. This is distinct from a deliberate pause.
    internal static bool IsOrphanParenthesis(string source,string translation)
    {
        var value = translation.AsSpan().Trim();
        if (value.Length != 1 || value[0] is not ('(' or ')' or '（' or '）')
            || source.Length is < 11 or > 1200 || source[^1] is not ('.' or '?' or '!' or '…')
            || source.Any(c => !char.IsAsciiLetter(c) && c is not (' ' or '.' or ',' or '!' or '?' or '…'
                or '-' or '—' or '–' or '\'' or '’' or '*'))
            || KeyInstruction.IsMatch(source) || ParenthesisTopic.IsMatch(source)) return false;
        return source.Count(char.IsAsciiLetter) >= 8
            && (ProseWord.Matches(source).Select(m => m.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).Count() == 3 || PausedLaugh.IsMatch(source));
    }

    private static readonly Regex PausedLaugh = DraftPattern(
        @"^[a-z]{4,10}(?:\.{3}|…) +(?:ha-ha|he-he|ho-ho)[.!?]$");
    private static readonly Regex ParenthesisTopic = DraftPattern(
        @"\b(?:parenthes[ei]s|parens?|brackets?|symbols?|punctuation|glyphs?|emoticons?)\b");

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

    // Compact generation can echo diamond-shaped stand-ins for names
    // after the real controls were restored. Check authored style wrappers
    // only. Do not take a symbol from UI, item names or an actual glyph.
    private const string SlotImitations = "◊◎◦\uF0B7";
    private static readonly Regex AppendedSlot = DraftPattern(@"(?:…|\.{3})\s*◊\s*的[\u3400-\u9fff]");
    private static readonly Regex GlyphTopic = DraftPattern(
        @"\b(?:diamonds?|circles?|dots?|symbols?|glyphs?|bullets?|marks?|icons?|rings?|shapes?|rhombus|targets?)\b");
    internal static bool HasImitationSlot(string source,string translation)
    {
        if (source.Length is < 12 or > 4096 || translation.Length > 8192
            || translation.AsSpan().IndexOfAny(SlotImitations) < 0 || source.AsSpan().IndexOfAny(SlotImitations) >= 0
            || source[0] != '{' || source[1] is not ('i' or 'u' or 'b') || source[2] != '}'
            || !source.EndsWith("{/" + source[1] + "}", StringComparison.Ordinal)
            || source.AsSpan(3,source.Length-7).IndexOfAny("{}[]\r\n") >= 0) return false;
        int words = EnglishLetters.Count(source);
        // Short asides normally lack sufficient evidence. A new possessive
        // subject after the final ellipsis is a separate, invented clause.
        bool tail = words == 2 && source.AsSpan(0,source.Length-4).EndsWith("...",StringComparison.Ordinal)
            && AppendedSlot.IsMatch(translation);
        return (words >= 3 || tail) && !GlyphTopic.IsMatch(source) && HanCharacter.IsMatch(translation);
    }

    private const string StrayGeometry = "⦊⦉⧄⧆⧺⦋";
    private static readonly Regex ExtraTurns = DraftPattern("[。！？?!…]—");
    private static readonly Regex SourceSentenceEnds = DraftPattern("[.?!]+");
    private static readonly Regex HanCharacter = DraftPattern(@"[\u3400-\u9fff]");

    private static readonly Regex PausedWord = DraftPattern(@"[a-z]+(?:['’-][a-z]+)*");

    // A Ren'Py interpolation immediately before the first pause can drift
    // several sentences into a long draft even when all control IDs survive.
    // Check the restored text only. Never move a variable to a guessed position.
    private static bool HasDisplacedRenPyVariable(string from, string to, string kind, string source, string value)
    {
        if (kind != "dialogue" || from is not ("auto" or "en") || to is not ("zh-CN" or "zh-TW")
            || source.Length is < 86 or > 4096 || value.Length is < 25 or > 8192) return false;
        int open = source.IndexOf('[');
        if (open < 40) return false;
        int close = source.IndexOf("]...", open, StringComparison.Ordinal);
        if (close <= open + 1 || close - open > 65 || source.Length - close - 4 < 40) return false;
        var name = source.AsSpan(open + 1, close - open - 1);
        if (char.IsAsciiDigit(name[0])) return false;
        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;

        int at = value.IndexOf('[');
        var slot = source.AsSpan(open, close - open + 1);
        if (at < 22 || !value.AsSpan(at).StartsWith(slot, StringComparison.Ordinal)
            || value.AsSpan().IndexOfAny("()（）{}\\\r\n") >= 0
            || value.AsSpan(at + slot.Length).IndexOfAny('[', ']') >= 0) return false;

        int han = 0, pauses = 0;
        bool clause = false;
        foreach (char c in value.AsSpan(0, at))
        {
            if (c is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff')
            {
                han++;
                clause = true;
            }
            else if (c is '…' or '.' or '!' or '?' or '。' or '！' or '？')
            {
                // A second pause needs intervening prose, even for spaced dots.
                if (clause) pauses++;
                clause = false;
            }
            else if (c is not (' ' or '\t' or '　' or '，' or ',' or '、' or '；' or '：')) return false;
        }
        if (han < 20 || pauses < 2) return false;
        return EnglishClause(source.AsSpan(0, open).Trim(' '), false)
            && EnglishClause(source.AsSpan(close + 4).Trim(' '), true);

        static bool EnglishClause(ReadOnlySpan<char> text, bool allowStops)
        {
            if (text.Length < 40 || !char.IsAsciiLetter(text[0])) return false;
            foreach (char c in text)
                if (!char.IsAsciiLetter(c) && c is not (' ' or ',' or '-' or '\'' or '’')
                    && !(allowStops && c is '.' or '!' or '?')) return false;
            return PausedWord.Matches(text.ToString()).Select(m => m.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(7).Count() == 7;
        }
    }

    private static readonly Regex ExtraTurnBoundary = DraftPattern(@"\)[ \t]+\(");
    private static readonly Regex ExtraTurnMarkup = DraftPattern(@"\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]");
    private static readonly Regex ExtraTurnWords = new(@"[A-Za-z]+(?:['’][A-Za-z]+)*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> ExtraTurnGrammar = new(StringComparer.OrdinalIgnoreCase)
    {
        "i", "me", "my", "myself", "you", "your", "it", "its", "is", "was", "we", "our", "he", "she", "they",
        "this", "that", "those", "these", "not", "never", "the", "a", "an", "and", "but", "for", "of", "in",
        "to", "at", "on", "why", "where", "when", "what", "how", "do", "did", "could", "would", "can", "am",
        "will", "if", "are", "or", "no", "with", "so", "have", "has", "her", "his", "him", "some"
    };
    private static readonly Regex ExtraTurnTopic = DraftPattern(
        @"\b(?:english|bilingual|translat\w*|interpret\w*|subtitles?|lyrics?|languages?|dictionary|original|quotes?|headings?|titles?|captions?)\b");
    private static readonly Regex ExtraTurnLabel = DraftPattern(
        @"\b(?:transcripts?|transcription|romanization|glossary|foreign|latin|spelling|locali[sz]\w*|sms|text messages?|proper names?|phone messages?|quotations?)\b");
    private static readonly Regex ExtraTurnUrl = DraftPattern(@"https?://|www\.");

    // Some whole-chapter drafts append another English turn to a
    // translated aside. Require a new boundary and English prose after
    // it. Never trim the tail, since it may contain one of the slots.
    private static bool HasExtraEnglishTurn(string source, string target)
    {
        if (!target.Contains(')') || !ExtraTurnBoundary.IsMatch(target)
            || ExtraTurnUrl.IsMatch(source) || ExtraTurnUrl.IsMatch(target)) return false;
        var src = ExtraTurnMarkup.Replace(source, "◆").Trim();
        var dst = ExtraTurnMarkup.Replace(target, "◆").Trim();
        if (src.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c))
            || ExtraTurnWords.Count(src) < 5 || ExtraTurnTopic.IsMatch(src) || ExtraTurnLabel.IsMatch(src)) return false;
        var boundary = ExtraTurnBoundary.Match(dst);
        if (!boundary.Success) return false;
        string head = dst[..boundary.Index];
        if (src.StartsWith('(') && src.EndsWith(')'))
        {
            if (!head.StartsWith('(')) return false;
            src = src[1..^1];
            head = head[1..];
        }
        if (src.AsSpan().IndexOfAny("()（）") >= 0 || head.AsSpan().IndexOfAny("()（）") >= 0
            || HanCharacter.Count(head) < 5 || EnglishLetters.IsMatch(head)) return false;
        var tail = dst[(boundary.Index + boundary.Length)..];
        if (!ProseWord.Matches(tail).Any(m => ExtraTurnGrammar.Contains(m.Value))) return false;
        int count = 0, lower = 0;
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ExtraTurnWords.Matches(tail))
        {
            count++;
            if (!match.Value.Any(char.IsAsciiLetterUpper)) lower++;
            distinct.Add(match.Value);
            if (count >= 5 && lower >= 3 && distinct.Count >= 4) return true;
        }
        return false;
    }

    // Match the chapter worker when recalling previously accepted machine
    // drafts. Preserve authored multi-speaker lines and decorative glyphs.
    internal static bool HasSplicedDialogue(string source,string translation)
    {
        if (source.Length > 4096 || translation.Length > 8192) return false;
        if (HasExtraEnglishTurn(source, translation)) return true;
        bool dash = translation.Contains('—');
        bool stray = translation.AsSpan().IndexOfAny(StrayGeometry) >= 0;
        if ((!dash && !stray) || source.Contains('—') || source.Contains("--",StringComparison.Ordinal)
            || source.AsSpan().IndexOfAny(StrayGeometry) >= 0
            || !EnglishLetters.IsMatch(source) || !HanCharacter.IsMatch(translation)) return false;
        if (stray && (dash || translation.Count(c => StrayGeometry.Contains(c)) >= 2)) return true;
        int count = ExtraTurns.Count(translation);
        return count >= 3 && EnglishLetters.Count(source) >= 3 && count > SourceSentenceEnds.Count(source) + 1;
    }

    // HY occasionally appends a heading before returning the remaining
    // controls. Even ordered tags can then be attached to the wrong word.
    private static readonly Regex InstructionEcho = DraftPattern(
        @"(?:^|[。！？.!?）)\]}]|……|——)\s*翻[译譯][结結]果(?:如下)?\s*(?:[:：]|\[|\{|\z)|保留[编編][号號]和占位符|(?:此处|此處|原文).{0,20}占位符");
    private static readonly Regex TranslationTopic = DraftPattern(
        @"translat|interpret|locali[sz]|language|subtitle|dictionary|place[- ]?holders?|\b(?:tokens?|slots?)\b|占位符|翻[译譯訳]|[译譯]文|번역");
    private static readonly Regex AddedNote = DraftPattern(
        @"[注註]\s*[:：]\s*(?:原文|原句|此处|此處|本句|这句|這句)");
    private static readonly Regex AuthoredNote = DraftPattern(
        @"\b(?:notes?|original|transcri[a-z]*|annotations?)\b|[注註]|原文");
    // A menu can echo multiple prompt headings without the word "translation".
    // Require the entire numbering directive plus a second independent label.
    private static readonly Regex MenuNumberDirective = DraftPattern(
        @"[（(]\s*保留[编編][号號]\s*[、,，]\s*[竖豎竪][线線]和(?:括[号號][内內])?代[号號]\s*[:：]\s*[（(]?\s*[0-9０-９]{3}\s*[）)]");
    private static readonly Regex MenuOutputHeading = DraftPattern(
        @"[（(]\s*(?:[译譯]文|呼[应應]提[问問]|[简簡][洁潔]自然)\s*[:：]");
    internal static bool HasInstructionEcho(string source,string translation) =>
        translation.Length <= 8192 && source.Length <= 4096
        && (translation.AsSpan().IndexOfAny('翻','注','註') >= 0 || translation.Contains("占位符",StringComparison.Ordinal)
            || translation.Contains("保留", StringComparison.Ordinal))
        && (InstructionEcho.IsMatch(translation) || AddedNote.IsMatch(translation) && !AuthoredNote.IsMatch(source)
            || MenuNumberDirective.IsMatch(translation) && MenuOutputHeading.IsMatch(translation)
               && !MenuNumberDirective.IsMatch(source))
        && !TranslationTopic.IsMatch(source) && EnglishLetters.IsMatch(source);
    private static readonly Regex EnglishLetters = DraftPattern("[a-z]{2,}");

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

    // A native English layer supplies stronger evidence than a language
    // preference alone. Only requeue unreviewed Latin prose in that scope.
    private static readonly Regex EnglishUiClause = new(
        @"\b(?:a|an|the|he|she|his|her|you|your|its|their|we|they|of|to|in|with|at|for|from|on|off|is|are|before|after|while|not|missing|failed|unable|awake|asleep|last|first)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static bool EnglishUiDraft(string[] parts,string value)
    {
        if (parts.Length!=5 || parts[2]!="ui" || parts[0] is not ("en" or "auto") || parts[1] is not ("zh-CN" or "zh-TW")
            || parts[4].Length is <2 or >1200 || value.Length>2400 || value.Any(c=>c is >= '\u3400' and <= '\u9fff')) return false;
        if (string.Equals(parts[4],value.Trim(),StringComparison.OrdinalIgnoreCase)
            && EnglishMenuLabel.Resolve(parts[3],parts[4],parts[1])!=null) return true;
        if (parts[4].Length<5 || !RenPyNativeLanguageContext.TryRead(parts[3],out var lang,out _)
            || !RenPySourceLanguageLayer.LanguageAliases("en").Contains(lang)
            || parts[4].Contains("://",StringComparison.Ordinal) || parts[4].Contains("www.",StringComparison.OrdinalIgnoreCase)) return false;
        var text=RenPyBaseLanguageProbe.Visible(parts[4]);
        if (!EnglishUiClause.IsMatch(text) || !LabelWord.IsMatch(RenPyBaseLanguageProbe.Visible(value))) return false;
        return LabelWord.Matches(text).Count>=3 || text.Equals("the end",StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("missing ",StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(", asleep",StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(", awake",StringComparison.OrdinalIgnoreCase);
    }

    // A bare number may be a jersey or seat number. Only consult old script
    // locations for this exact candidate, never to supply translation history.
    // A generic, unbound Ren'Py script key can come from an older pickle
    // scan. Do not infer provenance for UI, marked lines or other engines.
    private static bool IsNativeScriptCode(string kind, string context, string text) =>
        kind == "script" && RenPyNativeLanguageContext.TryRead(context, out _, out var location)
        && location.Length == 0 && RenPyCompiledMetadata.IsUnboundScriptCode(text);

    private static bool HasCachedDraftError(string[] parts, string? value, CacheDocument? document,
        bool rpgMaker = false, bool renPy = false)
    {
        if (parts.Length is not (4 or 5) || string.IsNullOrWhiteSpace(value)) return false;
        if (HasDefiniteDraftError(parts[0], parts[1], parts[2], parts[^1], value) || EnglishUiDraft(parts,value)
            || parts.Length == 5 && IsNativeScriptCode(parts[2], parts[3], parts[4])
            || !rpgMaker && (renPy || parts.Length == 5 && RenPyNativeLanguageContext.TryRead(parts[3], out _, out _))
                && HasDisplacedRenPyVariable(parts[0], parts[1], parts[2], parts[^1], value)
            || !rpgMaker && parts.Length == 5 && CommonGameUiTranslations.IsMistypedSavePageDraft(
                parts[0], parts[1], parts[2], parts[3], parts[4], value)
            || rpgMaker && RpgMakerTextSyntax.HasUntranslatedVisibleBracket(parts[^1], value, parts[1], parts[2], parts[0])) return true;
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
