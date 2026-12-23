namespace TranslatorLab.App;

internal sealed record HyLanguage(string Code, string Label, string EnglishName, bool GameTarget = true);

/// <summary>Model-supported source languages; game targets require the bundled font's scripts.</summary>
internal static class HyLanguageCatalog
{
    // Keep the validated language subset shared by Hy-MT3 and earlier GGUF models.
    // Target choices cover CJK, Latin and Cyrillic;
    // other source scripts can be translated into these without changing game fonts.
    internal static IReadOnlyList<HyLanguage> Languages { get; } = Array.AsReadOnly(new HyLanguage[]
    {
        new("zh-CN", "简体中文", "Simplified Chinese"), new("zh-TW", "繁体中文", "Traditional Chinese"),
        new("en", "英语", "English"), new("ja", "日语", "Japanese"), new("ru", "俄语", "Russian"),
        new("ko", "韩语", "Korean"), new("de", "德语", "German"), new("fr", "法语", "French"),
        new("es", "西班牙语", "Spanish"), new("it", "意大利语", "Italian"), new("pt", "葡萄牙语", "Portuguese"),
        new("pl", "波兰语", "Polish"), new("cs", "捷克语", "Czech"), new("nl", "荷兰语", "Dutch"),
        new("tr", "土耳其语", "Turkish"), new("vi", "越南语", "Vietnamese"), new("ms", "马来语", "Malay"),
        new("id", "印尼语", "Indonesian"), new("tl", "菲律宾语", "Filipino"), new("uk", "乌克兰语", "Ukrainian"),
        new("ar", "阿拉伯语", "Arabic", false), new("th", "泰语", "Thai", false),
        new("hi", "印地语", "Hindi", false), new("km", "高棉语", "Khmer", false),
        new("my", "缅甸语", "Burmese", false), new("fa", "波斯语", "Persian", false),
        new("gu", "古吉拉特语", "Gujarati", false), new("ur", "乌尔都语", "Urdu", false),
        new("te", "泰卢固语", "Telugu", false), new("mr", "马拉地语", "Marathi", false),
        new("he", "希伯来语", "Hebrew", false), new("bn", "孟加拉语", "Bengali", false),
        new("ta", "泰米尔语", "Tamil", false), new("bo", "藏语", "Tibetan", false),
        new("kk", "哈萨克语", "Kazakh", false), new("mn", "蒙古语", "Mongolian", false),
        new("ug", "维吾尔语", "Uyghur", false), new("yue", "粤语", "Cantonese", false),
    });

    internal static string? Normalize(string? code, bool allowAuto = false)
    {
        var value = code?.Trim().Replace('_', '-').ToLowerInvariant();
        if (allowAuto && value == "auto") return "auto";
        if (value is "zh" or "zh-cn" or "zh-hans" or "zh-sg") return "zh-CN";
        if (value is "zh-tw" or "zh-hk" or "zh-mo" or "zh-hant") return "zh-TW";
        if (value is null || value.Length == 0) return null;
        var root = value.Split('-', 2)[0];
        if (root == "fil") root = "tl";
        return Languages.FirstOrDefault(language => language.Code == root)?.Code;
    }

    internal static HyLanguage? Find(string? code) => Languages.FirstOrDefault(language => language.Code == Normalize(code));
    internal static bool SupportsTarget(string? code) => Find(code)?.GameTarget == true;
}
