using System.Text.Json;

namespace TranslatorLab.App;

/// <summary>Uses installed Windows faces first; packaged fonts remain the portable fallback.</summary>
internal static class WindowsFontResolver
{
    internal sealed record Face(string Family, string FileName);
    internal static IReadOnlyList<Face> Resolve(string targetLanguage, string? fontsDirectory = null)
    {
        fontsDirectory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        Face[] latin = [new("Segoe UI", "segoeui.ttf"),new("Arial", "arial.ttf"),new("Tahoma", "tahoma.ttf")];
        var tag = targetLanguage.Replace('_','-').ToLowerInvariant();
        Face[] regional = tag.Split('-')[0] switch
        {
            "ja" => [new("Yu Gothic", "YuGothR.ttc"),new("Meiryo", "meiryo.ttc"),new("Microsoft YaHei", "msyh.ttc")],
            "ko" => [new("Malgun Gothic", "malgun.ttf"),new("Microsoft YaHei", "msyh.ttc")],
            "zh" when tag is "zh-tw" or "zh-hk" or "zh-hant" => [new("Microsoft JhengHei", "msjh.ttc"),new("Microsoft YaHei", "msyh.ttc")],
            "zh" => [new("Microsoft YaHei", "msyh.ttc"),new("Microsoft JhengHei", "msjh.ttc"),new("SimSun", "simsun.ttc")],
            "hi" or "mr" or "bn" or "gu" or "ta" or "te" => [new("Nirmala UI", "Nirmala.ttc"),new("Nirmala UI", "Nirmala.ttf")],
            "th" or "km" => [new("Leelawadee UI", "LeelawUI.ttf")],
            "my" => [new("Myanmar Text", "mmrtext.ttf")],
            "bo" => [new("Microsoft Himalaya", "himalaya.ttf")],
            _ => [],
        };
        Face[] symbols = [new("Segoe UI Symbol", "seguisym.ttf"),new("Segoe UI Emoji", "seguiemj.ttf")];
        return regional.Concat(latin).Concat(symbols).Where(face => File.Exists(Path.Combine(fontsDirectory, face.FileName))).ToArray();
    }
    internal static void Apply(System.Diagnostics.ProcessStartInfo startInfo, string targetLanguage)
    {
        var faces = Resolve(targetLanguage);
        var fonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        startInfo.Environment["EN_CN_LT_FONT_FAMILIES"] = JsonSerializer.Serialize(faces.Select(face=>face.Family));
        startInfo.Environment["EN_CN_LT_FONT_FAMILY"] = faces.FirstOrDefault()?.Family ?? "";
        startInfo.Environment["EN_CN_LT_FONT"] = faces.FirstOrDefault()?.FileName ?? "";
        startInfo.Environment["EN_CN_LT_FONT_PATH"] = faces.Count>0 ? Path.Combine(fonts,faces[0].FileName) : "";
        startInfo.Environment["EN_CN_LT_LATIN_FONT"] = faces.FirstOrDefault(face=>face.Family=="Segoe UI")?.FileName ?? "";
        startInfo.Environment["EN_CN_LT_SYMBOL_FONT"] = faces.FirstOrDefault(face=>face.Family=="Segoe UI Symbol")?.FileName ?? "";
        startInfo.Environment["EN_CN_LT_EMOJI_FONT"] = faces.FirstOrDefault(face=>face.Family=="Segoe UI Emoji")?.FileName ?? "";
    }
}
