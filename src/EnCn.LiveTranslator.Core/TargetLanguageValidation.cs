using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

/// <summary>
/// A conservative script mismatch check, not a general language detector. It
/// rejects obvious Korean prose left in a non-Korean translation without
/// requiring every name, quoted term, number or placeholder to be translated.
/// </summary>
internal static class TargetLanguageValidation
{
    private static readonly Regex NonProse = new(
        @"(?:https?://|www\.)[^\s]+|__RPT[A-Za-z0-9_]*__|<[^>\r\n]*>|\{[^}\r\n]*\}|\[[^\]\r\n]*\]|%\([^)\r\n]+\)[#0 +\-]*\d*(?:\.\d+)?[A-Za-z]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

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
