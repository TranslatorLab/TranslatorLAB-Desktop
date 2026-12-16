using System.Text;
using static EnCn.LiveTranslator.UnityIl2Cpp.Il2Cpp;

namespace EnCn.LiveTranslator.UnityIl2Cpp;

internal sealed unsafe class LegacyFont
{
    private readonly nint _fontClass = Class("UnityEngine.TextRenderingModule.dll", "UnityEngine", "Font");
    private readonly Dictionary<string, nuint> _fonts = new(StringComparer.OrdinalIgnoreCase);

    internal nint Find(nint original, string text)
    {
        var glyphs = text.EnumerateRunes().Where(rune => !Rune.IsWhiteSpace(rune) && !Rune.IsControl(rune))
            .Select(rune => rune.Value).Distinct().ToArray();
        if (Covers(original, glyphs)) return original;
        // Legacy UI.Text uses one font asset for the whole control. Preserve
        // the game's private-use icons on mixed icon labels.
        if (glyphs.Any(point => point is (>= 0xe000 and <= 0xf8ff) or (>= 0xf0000 and <= 0x10fffd)))
            return 0;
        foreach (var variable in new[] { "EN_CN_LT_FONT_PATH", "EN_CN_LT_IL2CPP_FONT_FALLBACK" })
        {
            var path = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            if (!_fonts.TryGetValue(path, out var handle))
            {
                var font = il2cpp_object_new(_fontClass);
                Invoke(StringMethod(_fontClass, ".ctor", 1), font, [String(path)]);
                handle = Hold(font);
                _fonts.Add(path, handle);
            }
            var candidate = il2cpp_gchandle_get_target(handle);
            if (Covers(candidate, glyphs)) return candidate;
        }
        return 0;
    }

    private bool Covers(nint font, IReadOnlyList<int> points)
    {
        if (font == 0) return false;
        var method = Method(_fontClass, "HasCharacter", 1);
        foreach (var point in points)
        {
            var value = point;
            if (!Boolean(Invoke(method, font, [(nint)(&value)]))) return false;
        }
        return true;
    }
}
