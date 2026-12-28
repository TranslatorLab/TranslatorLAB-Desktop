using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class NativeTextPolicy
{
    // Per-entry script evidence, not a claim that an entire game is translated.
    // Keep substantial foreign prose eligible even when it contains a Han name.
    internal static bool IsAlreadyChinese(string text, string targetLanguage, string sourceLanguage = "auto",
        string nativeSourceLanguage = "")
    {
        // Removing display markup cannot introduce Han characters.
        if (!text.AsSpan().ContainsAnyInRange('\u3400', '\u9fff')) return false;
        if (!targetLanguage.Replace('_', '-').StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return false;
        // Explicit Chinese sources may request Simplified/Traditional conversion.
        if (sourceLanguage.Replace('_', '-').StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return false;
        // Japanese labels such as 無料/名前 contain only Han characters.
        // A declared Japanese source must not be bypassed on script alone.
        if (sourceLanguage.Trim().Replace('_', '-').Split('-')[0].Equals("ja", StringComparison.OrdinalIgnoreCase)) return false;
        if (nativeSourceLanguage == "ja") return false;
        var targetVariant = ChineseVariant(targetLanguage);
        var nativeVariant = ChineseVariant(nativeSourceLanguage);
        if (targetVariant.Length > 0 && nativeVariant.Length > 0 && targetVariant != nativeVariant) return false;
        var plain = Regex.Replace(text, @"\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]|<[^>\r\n]*>", "");
        var han = 0;
        var other = 0;
        foreach (var value in plain)
        {
            if (value is >= '\u3040' and <= '\u30ff' or >= '\uac00' and <= '\ud7af') return false;
            if (value is >= '\u3400' and <= '\u9fff') han++;
            else if (char.IsLetter(value)) other++;
        }
        return han > 0 && (other == 0 || han >= 4 && other <= Math.Max(6, han));
    }

    internal static string NativeLanguageHint(string language, string expectedLanguage, string targetLanguage)
    {
        var normalized = language.ToLowerInvariant().Replace('_', '-');
        // Managed target names describe the displayed layer. The optional source
        // suffix describes its generation settings, not the current language.
        var managed = Regex.Match(language, @"\Alive_translator_(schinese|tchinese|japanese)(?:_from_[A-Za-z0-9_]+)?\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (managed.Success) return managed.Groups[1].Value.ToLowerInvariant() switch
        {
            "japanese" => "ja", "tchinese" => "zh-TW", "schinese" => "zh-CN", _ => "",
        };
        if (RenPySourceLanguageLayer.LanguageAliases("ja").Contains(language) || language.Equals("jp", StringComparison.OrdinalIgnoreCase)
            || language.Equals("jpn", StringComparison.OrdinalIgnoreCase) || normalized == "ja-jp") return "ja";
        if (RenPySourceLanguageLayer.LanguageAliases("zh-TW").Contains(language)
            || normalized is "zh-hk" or "zh-hant" or "zh-tw" or "traditional-chinese" or "traditionalchinese" or "cht" or "tradch") return "zh-TW";
        if (RenPySourceLanguageLayer.LanguageAliases("zh-CN").Contains(language)
            || normalized is "zh-cn" or "zh-hans") return "zh-CN";
        if (language == expectedLanguage) return targetLanguage;
        return "";
    }

    private static string ChineseVariant(string language) => language.Replace('_', '-').ToLowerInvariant() switch
    {
        "zh" or "zh-cn" or "zh-hans" => "simplified",
        "zh-tw" or "zh-hk" or "zh-hant" => "traditional",
        _ => "",
    };
}
