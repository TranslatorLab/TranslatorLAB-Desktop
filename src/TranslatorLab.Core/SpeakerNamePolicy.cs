using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class SpeakerNamePolicy
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Controls = new(
        @"\[[^\]\r\n]*\]|\{[^{}\r\n]*\}|<[^<>\r\n]*>|__RPT_?[0-9]+__|ZXV[A-Z]|QX[0-9]+|\\[A-Za-z]+\[[0-9]+\]|%\([a-zA-Z0-9_]+\)[sd]",
        Options);
    private static readonly Regex Code = new(
        @"\A(?:[A-Za-z]|[A-Za-z]{2}[-_]?[0-9]+|[A-Z]\.(?:[A-Z]\.)+|NPC|MC|PC|AI|TV|DJ|CEO|VIP|FBI|CIA|GPS|USA|UK|UFO|ID)(?:[ -]?#?[0-9]+)?\z", Options);
    private static readonly Regex LatinWord = new(@"[A-Za-z]{2}", Options);
    private static readonly Regex Han = new(@"[\u3400-\u9fff]", Options);
    private static readonly Regex Thoughts = new(
        @"\A(?<owner>.+)['’]s +thoughts\z", Options | RegexOptions.IgnoreCase);

    internal static bool ChineseTarget(string sourceLanguage, string targetLanguage) =>
        sourceLanguage is "auto" or "en" && targetLanguage is "zh-CN" or "zh-TW";

    // Only reject machine drafts. A human may intentionally retain the original
    // spelling. Tags and interpolation variables are not visible name evidence.
    internal static bool IsUntranslated(string source, string translation, string targetLanguage)
    {
        if (targetLanguage is not ("zh-CN" or "zh-TW") || string.IsNullOrWhiteSpace(source)
            || string.IsNullOrWhiteSpace(translation)) return false;
        var label = Controls.Replace(source, " ").Trim();
        if (label.Length == 0 || Han.IsMatch(label)) return false;
        var result = Controls.Replace(translation, " ").Trim();
        if (result.StartsWith(label, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = result[label.Length..].TrimStart();
            if (suffix.StartsWith('→') || suffix.StartsWith("->", StringComparison.Ordinal)
                || suffix.StartsWith("=>", StringComparison.Ordinal)) return true;
        }
        // Legacy providers also used the name kind for whole sentences.
        if (label.Length > 96 || label.Count(char.IsWhiteSpace) > 5
            || label.EndsWith('.') && label.Count(char.IsWhiteSpace) >= 2 || label.IndexOfAny([',', '?', '!', '\n']) >= 0
            || !LatinWord.IsMatch(label) || Code.IsMatch(label)) return false;
        if (!Han.IsMatch(result)) return true;
        return ThoughtOwner(label) is { } owner && LatinWord.IsMatch(owner) && !Code.IsMatch(owner)
            && result.StartsWith(owner, StringComparison.OrdinalIgnoreCase);
    }

    // Exact character captions only. A comma can also separate several
    // actors, and an arbitrary possessive may be another person's name.
    internal readonly record struct State(string Owner, string Suffix);
    private static readonly Regex StateLabel = new(
        @"\A(?<owner>[^,，()\r\n]+?)(?:[,，] *(?<mode>[A-Za-z]+)| +\((?<mode>[A-Za-z]+)\)| +(?<mode>whispering|thinking|thoughts))\z",
        Options | RegexOptions.IgnoreCase);

    internal static State? ParseState(string text, string target)
    {
        if (text.Length is < 5 or > 110 || target is not ("zh-CN" or "zh-TW")) return null;
        if (!text.Contains(' ') && !text.Contains(',') && !text.Contains('，')) return null;
        bool tw=target=="zh-TW";
        if (ThoughtOwner(text) is {} person) return new(person,tw ? "的內心獨白" : "的内心独白");
        var match=StateLabel.Match(text);
        if (!match.Success) return null;
        string owner=match.Groups["owner"].Value.Trim();
        if (!TranslationCache.SimpleLabel(owner)) return null;
        var suffix=match.Groups["mode"].Value.ToLowerInvariant() switch
        {
            "whispering" => tw ? "，低語" : "，低语",
            "shouting" => "，大喊",
            "thinking" => "，思考中",
            "thoughts" => tw ? "的內心獨白" : "的内心独白",
            "narrating" => "，旁白",
            "asleep" => "，熟睡",
            "awake" => "，清醒",
            _ => null
        };
        return suffix==null ? null : new(owner,suffix);
    }

    internal static string? ThoughtOwner(string source)
    {
        if (source.Length > 110 || !source.EndsWith("thoughts", StringComparison.OrdinalIgnoreCase)) return null;
        var match = Thoughts.Match(source);
        if (!match.Success) return null;
        var owner = match.Groups["owner"].Value.Trim();
        return TranslationCache.SimpleLabel(owner) ? owner : null;
    }
}
