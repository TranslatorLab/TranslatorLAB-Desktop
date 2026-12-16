using System.Text;
using static EnCn.LiveTranslator.UnityIl2Cpp.Il2Cpp;

namespace EnCn.LiveTranslator.UnityIl2Cpp;

internal sealed unsafe class TmpFallback(nint fontClass, nint settingsClass)
{
    private readonly nint _create = StringMethod(fontClass, "CreateFontAsset", 9);
    private readonly nint _tryAdd = StringMethod(fontClass, "TryAddCharacters", 3);
    private readonly nint _settingsList = Method(settingsClass, "get_fallbackFontAssets");
    private readonly nint _fontList = Method(fontClass, "get_fallbackFontAssetTable");
    private readonly List<(nuint List, nint Font)> _inserted = new();
    private readonly HashSet<(nint List, nint Font)> _attached = new();
    private nuint _systemFont;
    private nuint _bundledFont;

    internal void Prepare(string text, nint originalFont)
    {
        // Private-use characters still use the game's font. Only request glyphs
        // in the scripts that need the Windows/portable CJK fallback.
        var glyphs = new StringBuilder();
        var seen = new HashSet<int>();
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value is (>= 0x2e80 and <= 0x9fff) or (>= 0xac00 and <= 0xd7af)
                    or (>= 0xf900 and <= 0xfaff) or (>= 0xff00 and <= 0xffef) or (>= 0x20000 and <= 0x323af)
                && seen.Add(rune.Value))
                glyphs.Append(rune.ToString());
        if (glyphs.Length == 0) return;

        var remaining = glyphs.ToString();
        _systemFont = EnsureFont(_systemFont, "EN_CN_LT_FONT_PATH");
        if (_systemFont != 0) remaining = AddGlyphs(_systemFont, remaining, originalFont);
        if (remaining.Length == 0) return;
        _bundledFont = EnsureFont(_bundledFont, "EN_CN_LT_IL2CPP_FONT_FALLBACK");
        if (_bundledFont != 0) AddGlyphs(_bundledFont, remaining, originalFont);
    }

    private nuint EnsureFont(nuint handle, string variable)
    {
        if (handle != 0) return handle;
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return 0;
        int face = 0, size = 48, padding = 5, render = 4165, atlas = 1024, dynamic = 1;
        byte multiple = 1;
        var font = Invoke(_create, args: [String(path), (nint)(&face), (nint)(&size), (nint)(&padding),
            (nint)(&render), (nint)(&atlas), (nint)(&atlas), (nint)(&dynamic), (nint)(&multiple)]);
        return font == 0 ? 0 : Hold(font);
    }

    private string AddGlyphs(nuint handle, string text, nint originalFont)
    {
        var font = il2cpp_gchandle_get_target(handle);
        nint missing = 0;
        byte features = 0;
        var complete = Boolean(Invoke(_tryAdd, font, [String(text), (nint)(&missing), (nint)(&features)]));
        var remaining = complete ? "" : ReadString(missing, text.Length);
        if (!complete && remaining.Length == 0) return text;
        var list = originalFont == 0 || _inserted.Count >= 64 ? 0 : Invoke(_fontList, originalFont);
        if (list == 0) list = Invoke(_settingsList);
        if (list != 0 && _attached.Add((list, font)))
        {
            var cls = il2cpp_object_get_class(list);
            if (!Boolean(Invoke(Method(cls, "Contains", 1), list, [font])))
            {
                Invoke(Method(cls, "Add", 1), list, [font]);
                _inserted.Add((Hold(list), font));
            }
        }
        return list == 0 ? text : remaining;
    }

    internal void Reset()
    {
        foreach (var (handle, font) in _inserted)
        {
            var list = il2cpp_gchandle_get_target(handle);
            try { Invoke(Method(il2cpp_object_get_class(list), "Remove", 1), list, [font]); }
            finally { il2cpp_gchandle_free(handle); }
        }
        _inserted.Clear();
        _attached.Clear();
    }
}
