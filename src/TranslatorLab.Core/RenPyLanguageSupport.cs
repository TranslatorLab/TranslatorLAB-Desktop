using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

/// <summary>
/// Native Ren'Py language control integration and font support. Keys are relative to
/// the game installation root and include game/. This class never writes files.
/// The installer owns collision/ownership checks for existing game files.
/// </summary>
internal static class RenPyLanguageSupport
{
    internal const string MenuPath = "game/zz_live_translator_languages.rpy";
    internal const string FontPath = "game/fonts/live_translator/NotoSansCJKsc-Regular.otf";
    internal const string LicensePath = "game/fonts/live_translator/OFL.txt";
    private const string RenPyFontPath = "fonts/live_translator/NotoSansCJKsc-Regular.otf";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly HashSet<string> ReservedIdentifiers = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue",
        "def", "del", "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in",
        "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
        "none", "_live_translator_fonts",
    };

    internal static IReadOnlyDictionary<string, byte[]> GetFiles(string languageName, string displayName,
        byte[] font, byte[] license, string? sourceRenPyLanguage = null, byte[]? latinFont = null, byte[]? latinLicense = null)
    {
        ArgumentNullException.ThrowIfNull(languageName);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(license);
        if (!Regex.IsMatch(languageName, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)
            || ReservedIdentifiers.Contains(languageName))
            throw new ArgumentException("The native language name must be a non-keyword Ren'Py identifier.", nameof(languageName));
        if (sourceRenPyLanguage is not null &&
            (!Regex.IsMatch(sourceRenPyLanguage, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant)
                || ReservedIdentifiers.Contains(sourceRenPyLanguage)))
            throw new ArgumentException("The source language must be a non-keyword Ren'Py identifier.", nameof(sourceRenPyLanguage));
        displayName = displayName.Trim();
        if (displayName.Length is 0 or > 120 || displayName.Any(character => char.IsControl(character) || character is '[' or ']' or '{' or '}'))
            throw new ArgumentException("The language label must be plain, single-line text without Ren'Py markup.", nameof(displayName));
        if (font.Length is < 12 or > 32 * 1024 * 1024 || !font.AsSpan(0, 4).SequenceEqual("OTTO"u8))
            throw new ArgumentException("The bundled language font must be a bounded OpenType font.", nameof(font));
        if (license.Length is 0 or > 128 * 1024 || !Utf8.GetString(license).Contains("SIL OPEN FONT LICENSE", StringComparison.Ordinal))
            throw new ArgumentException("The bundled font requires its SIL Open Font License.", nameof(license));

        // Per-language registration stays outside tl, including with deferred TL loading.
        // The shared menu is deliberately byte-identical for every language package.
        var registration = "# TranslatorLAB native language label; managed support v2.\n"
            + "init 900 python in _lt_native_languages:\n    names[" + Literal(languageName) + "] = u" + Literal(displayName)
            + "\n    managed_languages.add(" + Literal(languageName) + ")\n"
            + "    asset_languages[" + Literal(languageName) + "] = " + Literal(sourceRenPyLanguage ?? "english") + "\n";
        var fontScript = new StringBuilder("# Native language font; only translation statements are used in this tl directory.\n");
        fontScript.Append("translate ").Append(languageName).Append(" python:\n    _lt_native_languages.apply_gui_font()\n\n");
        fontScript.Append("# Shared font: ").Append(RenPyFontPath)
            .Append("\n# Registered language callback applies styles after deferred game style statements.\n");

        var menu = MenuTemplate;
        if (latinFont is not null)
        {
            if (latinFont.Length is < 12 or > 8 * 1024 * 1024 || !latinFont.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 1, 0, 0 })
                || latinLicense is null || latinLicense.Length is 0 or > 128 * 1024
                || !Utf8.GetString(latinLicense).Contains("SIL Open Font License", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The Latin fallback requires a bounded TrueType font and its license.", nameof(latinFont));
            menu = menu.Replace("latin_font = None", "latin_font = \"fonts/live_translator/NotoSans-Regular.ttf\"", StringComparison.Ordinal);
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [MenuPath] = Utf8.GetBytes(menu.Replace("\r\n", "\n", StringComparison.Ordinal)),
            ["game/zz_live_translator_language_" + languageName + ".rpy"] = Utf8.GetBytes(registration),
            ["game/tl/" + languageName + "/zz_live_translator_font.rpy"] = Utf8.GetBytes(fontScript.ToString()),
            [FontPath] = font.ToArray(),
            [LicensePath] = license.ToArray(),
        };
        if (latinFont is not null)
        {
            files["game/fonts/live_translator/NotoSans-Regular.ttf"] = latinFont.ToArray();
            files["game/fonts/live_translator/NotoSans-OFL.txt"] = latinLicense!.ToArray();
        }
        return files;
    }

    private static string Literal(string value) => JsonSerializer.Serialize(value);

    // Keep screens/init outside tl/<language>: config.defer_tl_scripts may defer that directory.
    // No persistent/preferences writes or config.language/default_language changes are made.
    // Share the exact export resolver with live sessions, without registering
    // an exported language, menu, callbacks or changing game preferences.
    internal static string LiveFontScript()
    {
        var text = MenuTemplate.ReplaceLineEndings("\n");
        var init = text.IndexOf("    try:\n", StringComparison.Ordinal);
        var names = text.IndexOf("    asset_languages =", StringComparison.Ordinal);
        var fonts = text.IndexOf("    def private_character(", StringComparison.Ordinal);
        var end = text.IndexOf("    def apply_gui_font(", StringComparison.Ordinal);
        if (!(0 <= init && init < names && names < fonts && fonts < end))
            throw new InvalidDataException("Incomplete Ren'Py font resolver.");
        return "init -899 python in _lt_live_fonts:\n" +
            text[init..names].Replace("latin_font = None", "latin_font = \"fonts/live_translator/NotoSans-Regular.ttf\"", StringComparison.Ordinal)
            + text[fonts..end];
    }

    private const string MenuTemplate = """
        # TranslatorLAB native language integration; managed support v2.
        # No overlay, always-shown screen, alternate picker, or automatic language change.
        # Supported game-owned controls use Ren'Py's native Language action and TL registry.

        init -900 python in _lt_native_languages:
            try:
                import builtins as _b
            except ImportError:
                import __builtin__ as _b
            import renpy as _r
            import renpy.exports as _api
            import store as _s
            import functools as _functools
            import ast as _ast
            import os as _os
            import struct as _struct
            import bisect as _bisect

            text_types = (_b.getattr(_b, "basestring", _b.str),)

            font = "fonts/live_translator/NotoSansCJKsc-Regular.otf"
            latin_font = None
            # Collection basenames are resolved by Ren'Py's own Windows font loader.
            # Validate the launcher's installed file before preferring its face.
            _font_dir = _os.path.join(_os.environ.get("WINDIR", "C:\\Windows"), "Fonts")
            _system_font = _os.environ.get("EN_CN_LT_FONT", "")
            _latin_system_font = _os.environ.get("EN_CN_LT_LATIN_FONT", "")
            symbol_font = _os.environ.get("EN_CN_LT_SYMBOL_FONT", "")
            emoji_font = _os.environ.get("EN_CN_LT_EMOJI_FONT", "")
            if _system_font and _os.path.isfile(_os.path.join(_font_dir, _system_font)):
                font = _system_font
            if _latin_system_font and _os.path.isfile(_os.path.join(_font_dir, _latin_system_font)):
                latin_font = _latin_system_font
            if not symbol_font or not _os.path.isfile(_os.path.join(_font_dir, symbol_font)):
                symbol_font = None
            if not emoji_font or not _os.path.isfile(_os.path.join(_font_dir, emoji_font)):
                emoji_font = None
            managed_languages = _b.set()
            # Bundled Chinese may use fonts that contain no Chinese glyphs.
            # Font coverage does not make an existing language translator-owned.
            font_languages = _b.set()
            asset_languages = {}
            names = {
                "english": u"English", "en": u"English",
                "schinese": u"简体中文", "simplified_chinese": u"简体中文", "zh_cn": u"简体中文",
                "tchinese": u"繁體中文", "traditional_chinese": u"繁體中文", "zh_tw": u"繁體中文",
                "japanese": u"日本語", "ja": u"日本語",
                "korean": u"한국어", "ko": u"한국어",
                "russian": u"Русский", "ru": u"Русский",
                "german": u"Deutsch", "de": u"Deutsch",
                "french": u"Français", "fr": u"Français",
                "spanish": u"Español", "es": u"Español",
            }

            def available():
                # Shared font assets live outside tl so native language discovery stays clean.
                return _b.sorted((name for name in _api.known_languages()
                    if _b.isinstance(name, text_types) and name in managed_languages),
                    key=lambda name: (names.get(name, name).lower(), name))

            def label(name):
                value = names.get(name, name)
                # Existing game-owned language IDs are untrusted display data, never text tags.
                return value.replace("[", "[[").replace("{", "{{")

            def private_character(code):
                return 0xe000 <= code <= 0xf8ff or 0xf0000 <= code <= 0xffffd or 0x100000 <= code <= 0x10fffd

            # Read installed/managed Unicode cmap tables, never allocate a Unicode map.
            # The first TTC face matches Ren'Py's unqualified collection filename.
            # Independent glyph routing prevents a missing letter from silently
            # becoming .notdef merely because another installed font contains it.
            def font_caches():
                # Function attributes stay out of rollback/save-store data, like
                # the existing prepared FontGroup inventory below.
                if not _b.hasattr(font_caches, "cmaps"):
                    font_caches.cmaps = _b.dict()
                    font_caches.bytes = 0
                    font_caches.routes = _b.dict()
                    font_caches.missing = _b.set()
                return font_caches

            def font_location(name):
                if not name:
                    return None
                if _os.path.basename(name) == name:
                    return _os.path.join(_font_dir, name)
                if name in ("fonts/live_translator/NotoSansCJKsc-Regular.otf",
                            "fonts/live_translator/NotoSans-Regular.ttf"):
                    # Live fonts are mounted on the external search path. Probe
                    # the same file the engine sees, never the working directory.
                    try:
                        mounted = _r.loader.transfn(name)
                        if mounted and _os.path.isfile(mounted):
                            return mounted
                    except Exception:
                        pass
                    game_dir = _b.getattr(_r.config, "gamedir", None)
                    if game_dir:
                        return _os.path.join(game_dir, name)
                return None

            def installed_cmap(name):
                path = font_location(name)
                if path is None:
                    return None
                cache = font_caches()
                if name in cache.cmaps:
                    return cache.cmaps[name]
                value = None
                try:
                    size = _os.path.getsize(path)
                    if size < 12 or size > 64 * 1024 * 1024:
                        return None
                    with _b.open(path, "rb") as stream:
                        header = stream.read(12)
                        offset = 0
                        if header[:4] == b"ttcf":
                            count = _struct.unpack_from(">I", header, 8)[0]
                            if count < 1 or count > 4096:
                                return None
                            offset = _struct.unpack(">I", stream.read(4))[0]
                            if offset > size - 12:
                                return None
                            stream.seek(offset)
                            header = stream.read(12)
                        count = _struct.unpack_from(">H", header, 4)[0]
                        if count > 4096 or offset + 12 + count * 16 > size:
                            return None
                        records = stream.read(count * 16)
                        for index in _b.range(count):
                            tag, checksum, start, length = _struct.unpack_from(">4sIII", records, index * 16)
                            if tag != b"cmap":
                                continue
                            if length < 4 or length > 1024 * 1024 or start + length > size:
                                break
                            stream.seek(start)
                            table = stream.read(length)
                            entries = _struct.unpack_from(">H", table, 2)[0]
                            if entries > 4096 or 4 + entries * 8 > length:
                                break
                            candidates = []
                            for entry in _b.range(entries):
                                platform, encoding, sub = _struct.unpack_from(">HHI", table, 4 + entry * 8)
                                if sub + 2 > length or not (platform == 0 or platform == 3 and encoding in (1, 10)):
                                    continue
                                form = _struct.unpack_from(">H", table, sub)[0]
                                if form not in (4, 12):
                                    continue
                                score = (100 if platform == 3 and encoding == 10 else
                                         90 if platform == 0 and form == 12 else
                                         80 if platform == 3 and encoding == 1 else 70)
                                candidates.append((score, sub, form))
                            if not candidates:
                                break
                            score, sub, form = _b.max(candidates)
                            if form == 12:
                                total = _struct.unpack_from(">I", table, sub + 4)[0]
                                groups = _struct.unpack_from(">I", table, sub + 12)[0]
                                if groups > 65536 or total < 16 or sub + total > length or 16 + groups * 12 > total:
                                    break
                                data = table[sub:sub + total]
                                starts = [_struct.unpack_from(">I", data, 16 + item * 12)[0]
                                          for item in _b.range(groups)]
                            else:
                                total = _struct.unpack_from(">H", table, sub + 2)[0]
                                groups = _struct.unpack_from(">H", table, sub + 6)[0] // 2
                                if groups > 8192 or total < 16 + groups * 8 or sub + total > length:
                                    break
                                data = table[sub:sub + total]
                                starts = [_struct.unpack_from(">H", data, 14 + item * 2)[0]
                                          for item in _b.range(groups)]
                            if cache.bytes + _b.len(data) <= 4 * 1024 * 1024:
                                value = (form, data, starts, groups)
                                cache.bytes += _b.len(data)
                            break
                except Exception:
                    pass
                if _b.len(cache.cmaps) < 32:
                    cache.cmaps[name] = value
                return value

            def installed_has_character(name, code):
                cmap = installed_cmap(name)
                if cmap is None:
                    return None
                form, data, starts, count = cmap
                if form == 12:
                    index = _bisect.bisect_right(starts, code) - 1
                    if index < 0:
                        return False
                    start, end, glyph = _struct.unpack_from(">III", data, 16 + index * 12)
                    return code <= end and glyph + code - start != 0
                if code > 0xffff:
                    return False
                index = _bisect.bisect_left(starts, code)
                if index >= count:
                    return False
                start = _struct.unpack_from(">H", data, 16 + count * 2 + index * 2)[0]
                if code < start:
                    return False
                delta = _struct.unpack_from(">h", data, 16 + count * 4 + index * 2)[0]
                location = 16 + count * 6 + index * 2
                distance = _struct.unpack_from(">H", data, location)[0]
                if distance == 0:
                    return (code + delta) & 0xffff != 0
                location += distance + 2 * (code - start)
                if location + 2 > _b.len(data):
                    return False
                glyph = _struct.unpack_from(">H", data, location)[0]
                return glyph != 0 and (glyph + delta) & 0xffff != 0

            def preferred_font(code):
                if emoji_font and (0x1f000 <= code <= 0x1faff):
                    return emoji_font
                if latin_font and (code <= 0x52f or 0x1c80 <= code <= 0x1fff
                        or 0x2de0 <= code <= 0x2dff or 0xa640 <= code <= 0xa7ff
                        or 0xab30 <= code <= 0xab6f):
                    return latin_font
                if symbol_font and 0x2000 <= code <= 0x2bff:
                    return symbol_font
                return font

            # Check only the relevant installed faces. Do not ship system fonts.
            def script_candidates(code):
                if 0x900 <= code <= 0xdff or 0xa8e0 <= code <= 0xa8ff:
                    return ("Nirmala.ttc", "Nirmala.ttf")
                if 0xe00 <= code <= 0xeff or 0x1780 <= code <= 0x17ff or 0x19e0 <= code <= 0x19ff:
                    return ("LeelawUI.ttf", "Leelawad.ttf")
                if 0xf00 <= code <= 0xfff:
                    return ("himalaya.ttf",)
                if 0x1000 <= code <= 0x109f or 0xa9e0 <= code <= 0xa9ff or 0xaa60 <= code <= 0xaa7f:
                    return ("mmrtext.ttf",)
                return ()

            def character_font(code):
                # Caches are shared by all groups and bounded independently of text.
                if code < 32 or code == 0x7f:
                    return preferred_font(code)
                cache = font_caches()
                if code in cache.routes:
                    return cache.routes[code]
                selected = preferred_font(code)
                coverage = installed_has_character(selected, code)
                if coverage is False or (coverage is None and _b.getattr(_r.config, "gamedir", None)):
                    # A Japanese Windows installation can have a partial CJK
                    # face but no Chinese face. Prefer the verified SC fallback.
                    target = _os.environ.get("EN_CN_LT_TARGET_LANGUAGE", "").lower().replace("_", "-")
                    chinese = ("fonts/live_translator/NotoSansCJKsc-Regular.otf",) if target in ("zh-cn", "zh-hans", "zh") else ()
                    candidates = script_candidates(code) + chinese + (font, latin_font, symbol_font, emoji_font,
                                  "msyh.ttc", "msjh.ttc", "YuGothR.ttc", "malgun.ttf",
                                  "segoeui.ttf", "arial.ttf", "tahoma.ttf", "seguisym.ttf", "seguiemj.ttf",
                                  "fonts/live_translator/NotoSansCJKsc-Regular.otf",
                                  "fonts/live_translator/NotoSans-Regular.ttf")
                    match = None
                    for candidate in candidates:
                        if candidate and installed_has_character(candidate, code) is True:
                            match = candidate
                            break
                    if match is not None:
                        selected = match
                    elif code not in cache.missing and _b.len(cache.missing) < 128:
                        cache.missing.add(code)
                        logger = _b.getattr(_r, "log", None)
                        if _b.callable(logger):
                            logger("lt_native_font_missing U+%04X" % code)
                if _b.len(cache.routes) < 2048:
                    cache.routes[code] = selected
                return selected

            class NativeFontGroup(_s.FontGroup):
                # Route only characters actually rendered; never allocate whole PUA maps.
                def __init__(self, original):
                    _s.FontGroup.__init__(self)
                    try:
                        self.add(font, None, None)
                    except TypeError:
                        # Ren'Py 6.99 requires integer ranges and stores them as
                        # intervals. New engines use the constant-size default above.
                        self.add(font, 0, 0x10ffff)
                    self.original = original
                    self._lt_native_font = True

                def source_segments(self, selected, text):
                    if selected is not True:
                        # Absolute Windows paths avoid a same-named game asset
                        # shadowing the installed face whose cmap was verified.
                        # Bundled names must stay game-relative. Ren'Py parses
                        # an @ in the install directory as a face index separator.
                        if _os.path.basename(selected) == selected and installed_cmap(selected) is not None:
                            selected = font_location(selected).replace("\\", "/")
                        yield selected, text
                    elif _b.isinstance(self.original, _s.FontGroup):
                        for item in self.original.segment(text):
                            yield item
                    else:
                        yield self.original, text

                def segment(self, text):
                    current = None
                    pieces = []
                    index = 0
                    # Ren'Py applies explicit FontGroup remaps before selecting a
                    # font. The input can be ordinary Unicode even when its
                    # mapped glyph is a private icon; preserve those mappings by
                    # delegating the original input to the original group.
                    remaps = (_b.getattr(self.original, "char_map", {})
                              if _b.isinstance(self.original, _s.FontGroup) else {})
                    while index < _b.len(text):
                        character = text[index:index + 1]
                        code = _b.ord(character)
                        index += 1
                        # Also recognize supplementary PUA on a narrow Python 2 build.
                        if 0xd800 <= code <= 0xdbff and index < _b.len(text):
                            low = _b.ord(text[index:index + 1])
                            if 0xdc00 <= low <= 0xdfff:
                                character += text[index:index + 1]
                                code = 0x10000 + (code - 0xd800) * 0x400 + low - 0xdc00
                                index += 1
                        # Variation selectors belong to their preceding glyph and
                        # must not split emoji/arrow shaping across font segments.
                        if current is not None and (code in (0x200c, 0x200d, 0xfeff)
                                or 0xfe00 <= code <= 0xfe0f or 0xe0100 <= code <= 0xe01ef):
                            selected = current
                        else:
                            selected = True if private_character(code) or code in remaps else character_font(code)
                        if current is not None and selected != current:
                            for item in self.source_segments(current, u"".join(pieces)):
                                yield item
                            pieces = []
                        current = selected
                        pieces.append(character)
                    if pieces:
                        for item in self.source_segments(current, u"".join(pieces)):
                            yield item

            def language_font(original, groups):
                if original is None or original == font or _b.getattr(original, "_lt_native_font", False):
                    return original
                # Resolve existing aliases without mutating the game's font-name map.
                aliases = _b.getattr(_r.config, "font_name_map", {})
                seen = _b.set()
                while _b.isinstance(original, text_types) and original in aliases and original not in seen:
                    seen.add(original)
                    original = aliases[original]
                if _b.isinstance(original, text_types) and original in aliases:
                    return original
                if original == font or _b.getattr(original, "_lt_native_font", False):
                    return original
                if not (_b.isinstance(original, text_types) or _b.isinstance(original, _s.FontGroup)):
                    return original
                # Games can construct short-lived FontGroups at runtime. Retaining
                # every group by id would keep all of those objects alive forever.
                if _b.isinstance(original, _s.FontGroup):
                    return NativeFontGroup(original)
                key = original
                if key in groups:
                    return groups[key]
                group = NativeFontGroup(original)
                if _b.len(groups) < 2048:
                    groups[key] = group
                return group

            def prepare_font_inventory():
                # Run before the first translated screen. list_files includes RPA
                # members; never replace the original font files or alias tables.
                if _b.getattr(prepare_font_inventory, "ready", False):
                    return
                groups = {}
                paths = _b.sorted(path for path in _api.list_files(common=True)
                    if _b.isinstance(path, text_types)
                    and path.lower().endswith((".ttf", ".otf", ".ttc")))
                for path in paths:
                    language_font(path, groups)
                for value in _b.list(_b.getattr(_r.config, "font_name_map", {}).values()):
                    language_font(value, groups)
                # Include declared system fonts and collection face references,
                # which may not be separate files in the game resource inventory.
                for styled in _b.list(_r.style.styles.values()):
                    for values in _b.getattr(styled, "properties", ()):
                        if not _b.isinstance(values, _b.dict):
                            continue
                        for name, value in values.items():
                            if name in ("font", "idle_font", "hover_font", "insensitive_font",
                                    "selected_font", "selected_idle_font", "selected_hover_font",
                                    "selected_insensitive_font"):
                                language_font(value, groups)
                # Function attributes are runtime caches, not changing save-store data.
                prepare_font_inventory.groups = groups
                prepare_font_inventory.paths = _b.tuple(paths)
                prepare_font_inventory.ready = True

            def native_font_enabled():
                language = _r.game.preferences.language
                if language in managed_languages or language in font_languages:
                    return True
                # An attached translator owns the output language even when the
                # player selects another native source layer. Resolve glyphs at
                # drawing time; leave preferences, original styles and PUA alone.
                # The bridge lives in an init-python-hide scope, not the save
                # store. Its start hook registers a weak runtime reference on
                # this function, like the font caches below.
                reference = _b.getattr(native_font_enabled, "live_bridge", None)
                bridge = reference() if _b.callable(reference) else None
                return (_b.getattr(bridge, "enabled", False) is True
                    and _b.bool(_b.getattr(bridge, "font", "")))

            def make_font_subsegment(original, segment_type):
                @_functools.wraps(original)
                def native_font_subsegment(segment, text):
                    if not native_font_enabled():
                        return original(segment, text)
                    prepare_font_inventory()
                    groups = prepare_font_inventory.groups
                    # A runtime-created style, external font or font tag can name a
                    # font that did not exist in the startup inventory. Resolve it at
                    # this common glyph boundary before rendering, without a miss.
                    replacement = language_font(segment.font, groups)
                    if replacement is segment.font:
                        return original(segment, text)
                    # TextSegment's own copy constructor preserves size, colour,
                    # effects and timing. Do not touch Text.text, tokens or menu values.
                    adapted = segment_type(segment)
                    adapted.font = replacement
                    return original(adapted, text)
                native_font_subsegment._lt_native_font_subsegment = True
                return native_font_subsegment

            def install_font_resolver():
                # Both named/inline styles and {font=...} tags reach subsegment.
                # FontGroup then keeps PUA icons on their original font. Registering
                # filenames as aliases instead would break later FontGroup.add calls.
                from renpy.text.text import TextSegment
                original = TextSegment.subsegment
                if not _b.getattr(original, "_lt_native_font_subsegment", False):
                    TextSegment.subsegment = make_font_subsegment(original, TextSegment)

            def apply_gui_font():
                prepare_font_inventory()
                # Standard gui is restored by Ren'Py on every language change. Do not
                # modify a custom non-restored store and leak the font into the original language.
                if "gui" not in _r.config.translate_clean_stores or not _b.hasattr(_s, "gui"):
                    return
                groups = {}
                # One temporary cache is shared with the final style callback. A function
                # attribute is not a runtime store variable and is cleared after this cycle.
                apply_gui_font.cycle_groups = groups
                for attribute in ("text_font", "name_text_font", "interface_text_font", "system_font",
                        "button_text_font", "choice_button_text_font"):
                    original = _b.getattr(_s.gui, attribute, None)
                    if original is not None:
                        _b.setattr(_s.gui, attribute, language_font(original, groups))

            def apply_style_fonts():
                # Ren'Py restores its init style backup before this callback, and runs
                # deferred game style declarations before us. A live session in
                # another native source layer adapts only temporary subsegments;
                # otherwise its original styles could retain a target FontGroup
                # after that session is disabled without another language change.
                language = _r.game.preferences.language
                if language not in managed_languages and language not in font_languages:
                    return
                styles = _b.getattr(_r.style, "styles", None)
                if not _b.isinstance(styles, _b.dict):
                    return
                groups = _b.getattr(apply_gui_font, "cycle_groups", {})
                for styled in _b.list(styles.values()):
                    properties = _b.getattr(styled, "properties", None)
                    if not _b.isinstance(properties, (_b.list, _b.tuple)):
                        continue
                    explicit = {}
                    for values in properties:
                        if _b.isinstance(values, _b.dict):
                            for name, value in values.items():
                                if name in ("font", "idle_font", "hover_font", "insensitive_font", "selected_font",
                                        "selected_idle_font", "selected_hover_font", "selected_insensitive_font"):
                                    explicit[name] = value
                    for name, value in explicit.items():
                        replacement = language_font(value, groups)
                        if replacement is not value:
                            _b.setattr(styled, name, replacement)
                apply_gui_font.cycle_groups = {}

            def raw_method(method):
                # Python 2 descriptors must not bind the replacement to the old class.
                return _b.getattr(method, "__func__", _b.getattr(method, "im_func", method))

            def node_key(node):
                return (_b.tuple(_b.getattr(node, "location", ())), _b.getattr(node, "variable", None))

            def walk_nodes(root):
                pending = [root]
                seen = _b.set()
                while pending and _b.len(seen) < 8192:
                    node = pending.pop()
                    if _b.id(node) in seen:
                        continue
                    seen.add(_b.id(node))
                    yield node
                    pending.extend(_b.getattr(node, "children", ()))
                    # A `use game_menu(...):` transclusion lives in SLUse.block,
                    # not children. Native preferences commonly put all controls here.
                    block = _b.getattr(node, "block", None)
                    if block is not None and _b.hasattr(block, "children"):
                        pending.append(block)
                    for condition, block in _b.getattr(node, "entries", ()):
                        pending.append(block)

            def compact(expression):
                return u"".join(expression.split()) if _b.isinstance(expression, text_types) else u""

            def language_pairs(value):
                if not _b.isinstance(value, (_b.list, _b.tuple)) or not 1 <= _b.len(value) <= 128:
                    return False
                return _b.all(_b.isinstance(item, (_b.list, _b.tuple)) and _b.len(item) == 2
                    and _b.isinstance(item[0], text_types)
                    and (item[1] is None or _b.isinstance(item[1], text_types)) for item in value)

            def make_language_default(original, keys):
                @_functools.wraps(original)
                def native_language_default(node, context):
                    result = original(node, context)
                    if node_key(node) not in keys:
                        return result
                    scope = context.scope
                    existing = scope.get("available_langs")
                    if not language_pairs(existing):
                        return result
                    additions = [language for language in available()
                        if not _b.any(item[1] == language for item in existing)]
                    if additions:
                        # A screen-local copy; never append to the game's original list.
                        existing = _b.list(existing) + [(label(language), language) for language in additions]
                        scope["available_langs"] = existing
                    active = _r.game.preferences.language
                    if active in managed_languages and "current_index" in scope:
                        # Migrate an existing/loaded scope by actual language identity.
                        # The initial index default still runs normally after this node.
                        for index, item in _b.enumerate(existing):
                            if item[1] == active:
                                if scope["current_index"] != index:
                                    scope["current_index"] = index
                                break
                    return result
                native_language_default._lt_native_language_default = True
                return native_language_default

            def make_language_arrow(original, locations):
                @_functools.wraps(original)
                def native_language_arrow(action, *args, **kwargs):
                    screen = _r.display.screen.current_screen()
                    definition = _b.getattr(screen, "screen", None)
                    ast = _b.getattr(definition, "ast", None)
                    if args or kwargs or _b.tuple(_b.getattr(ast, "location", ())) not in locations:
                        return original(action, *args, **kwargs)
                    scope = screen.scope
                    pairs = scope.get("available_langs")
                    index = scope.get("current_index")
                    change = _b.getattr(action, "change", None)
                    if (not language_pairs(pairs) or not _b.isinstance(index, _b.int)
                            or not 0 <= index < _b.len(pairs) or change not in (-1, 1)):
                        return original(action, *args, **kwargs)
                    next_index = (index + change) % _b.len(pairs)
                    language = pairs[next_index][1]
                    if _r.game.preferences.language not in managed_languages and language not in managed_languages:
                        return original(action, *args, **kwargs)
                    # This matched native arrow's only other work is its local index/lang
                    # update and restart. Replace its direct preference assignment with
                    # Language so TL loading, font callbacks and native rollback run.
                    _api.run(_s.Language(language))
                    scope["current_index"] = next_index
                    scope["lang"] = language or "english"
                    _api.restart_interaction()
                native_language_arrow._lt_native_language_arrow = True
                return native_language_arrow

            def audited_language_arrow(code):
                # Only the reviewed Steps selector may have its direct assignment
                # replaced. Similar names/API calls do not prove identical side effects.
                if (code is None or _b.getattr(code, "co_name", None) != "__call__"
                        or not code.co_filename.replace("\\", "/").endswith("/0actions.rpy")):
                    return False
                reference = _b.getattr(audited_language_arrow, "reference", None)
                if reference is None:
                    source = (
                        "def __call__(self):\n"
                        "    cs = renpy.current_screen()\n"
                        "    available_langs = cs.scope['available_langs']\n"
                        "    current_index = cs.scope['current_index']\n"
                        "    current_index += self.change\n"
                        "    if current_index == len(available_langs):\n"
                        "        current_index = 0\n"
                        "    elif current_index == -1:\n"
                        "        current_index = len(available_langs) - 1\n"
                        "    if _preferences.language and available_langs[current_index][1] and "
                        "('chinese' in available_langs[current_index][1] or 'chinese' in _preferences.language):\n"
                        "        renpy.run(Language(available_langs[current_index][1]))\n"
                        "    else:\n"
                        "        _preferences.language = available_langs[current_index][1]\n"
                        "    cs.scope['current_index'] = current_index\n"
                        "    if available_langs[current_index][1]:\n"
                        "        cs.scope['lang'] = available_langs[current_index][1]\n"
                        "    else:\n"
                        "        cs.scope['lang'] = 'english'\n"
                        "    renpy.restart_interaction()\n")
                    # Compile without executing. Compare under this game's Python
                    # version; line numbers/filenames are intentionally not bytecode.
                    module = _b.compile(source, "<native-language-selector-contract>", "exec")
                    reference = _b.next(item for item in module.co_consts
                        if _b.getattr(item, "co_name", None) == "__call__")
                    audited_language_arrow.reference = reference
                return _b.all(_b.getattr(code, field) == _b.getattr(reference, field)
                    for field in ("co_code", "co_names", "co_consts", "co_varnames", "co_argcount", "co_freevars"))

            def indexed_selector(root, nodes):
                if _b.getattr(root, "name", None) != "preferences":
                    return None
                defaults = [node for node in nodes if _b.type(node).__name__ == "SLDefault"]
                lists = [node for node in defaults if node.variable == "available_langs"]
                indexes = [node for node in defaults if node.variable == "current_index"
                    and compact(node.expression) == "get_lang_index(available_langs)"]
                if (_b.len(lists) != 1 or _b.len(indexes) != 1
                        or lists[0].location[1] >= indexes[0].location[1]):
                    return None
                try:
                    pairs = _ast.literal_eval(lists[0].expression)
                except (ValueError, SyntaxError):
                    return None
                if not language_pairs(pairs) or not _b.any(item[1] is None for item in pairs):
                    return None
                actions = _b.set(compact(value) for node in nodes
                    for key, value in _b.getattr(node, "keyword", ()) if key == "action")
                labels = _b.set(compact(value) for node in nodes for value in _b.getattr(node, "positional", ()))
                if (not {"ChangeLanguage(-1)", "ChangeLanguage(1)"}.issubset(actions)
                        or "available_langs[current_index][0]" not in labels):
                    return None
                arrow = _b.getattr(_s, "ChangeLanguage", None)
                method = raw_method(_b.getattr(arrow, "__call__", None))
                code = _b.getattr(method, "__code__", _b.getattr(method, "func_code", None))
                if not audited_language_arrow(code):
                    return None
                return lists[0], arrow, method

            def native_widget_kind(node):
                # Ren'Py 7.4 SLDisplayable has no name. Match the actual built-in
                # parser targets and MultiBox layout, never a callable's guessed name.
                displayable = _b.getattr(node, "displayable", None)
                if displayable is _r.ui._textbutton:
                    return "textbutton"
                if displayable is _b.getattr(_r.display.layout, "Grid", None) and displayable is not None:
                    return "grid"
                if displayable is _r.display.layout.MultiBox:
                    if _b.any(key == "layout" for key, value in _b.getattr(node, "keyword", ())):
                        return None
                    layout = _b.getattr(node, "default_keywords", {}).get("layout")
                    return {"horizontal": "hbox", "vertical": "vbox"}.get(layout)
                return None

            def literal_language_button(node):
                if (native_widget_kind(node) != "textbutton" or _b.getattr(node, "children", ())
                        or _b.getattr(node, "atl_transform", None) is not None
                        or _b.getattr(node, "variable", None) is not None):
                    return False, None
                keywords = _b.dict(_b.getattr(node, "keyword", ()))
                # Absolute positions/ids/side effects cannot be safely duplicated.
                if _b.any(key in keywords for key in ("id", "xpos", "ypos", "pos", "xanchor", "yanchor",
                        "anchor", "at", "clicked", "hovered", "unhovered", "alternate", "selected", "sensitive")):
                    return False, None
                try:
                    expression = _ast.parse(keywords.get("action", ""), mode="eval").body
                    tail = None
                    if _b.isinstance(expression, _ast.List) and expression.elts:
                        actions = expression.elts
                        expression = actions[0]
                        tail = []
                        # Reviewed native first-run picker contract. Preserve its
                        # completion flag and Return; never copy arbitrary callbacks.
                        for action in actions[1:]:
                            if (not _b.isinstance(action, _ast.Call)
                                    or not _b.isinstance(action.func, _ast.Name)
                                    or action.keywords or _b.getattr(action, "starargs", None)
                                    or _b.getattr(action, "kwargs", None)):
                                return False, None
                            if action.func.id == "Return" and not action.args:
                                tail.append("Return()")
                            elif action.func.id == "SetVariable" and _b.len(action.args) == 2:
                                name, value = [_ast.literal_eval(arg) for arg in action.args]
                                if name != "persistent.lang_chosen" or value is not True:
                                    return False, None
                                tail.append("SetVariable('persistent.lang_chosen', True)")
                            else:
                                return False, None
                        if tail not in (["Return()"], ["SetVariable('persistent.lang_chosen', True)", "Return()"]):
                            return False, None
                        tail = _b.tuple(tail)
                    if (not _b.isinstance(expression, _ast.Call) or not _b.isinstance(expression.func, _ast.Name)
                            or expression.func.id != "Language" or _b.len(expression.args) != 1
                            or expression.keywords or _b.getattr(expression, "starargs", None)
                            or _b.getattr(expression, "kwargs", None)):
                        return False, None
                    language = _ast.literal_eval(expression.args[0])
                    if language is not None and not _b.isinstance(language, text_types):
                        return False, None
                    if _b.len(node.positional) != 1:
                        return False, None
                    return True, (language, tail)
                except (ValueError, SyntaxError):
                    return False, None

            def extend_button_groups(nodes, slast):
                count = 0
                for parent in nodes:
                    # Add inside the game's existing flow layout, keeping its labels,
                    # native action, navigation and styles. Never add a screen or panel.
                    layout = native_widget_kind(parent)
                    if layout not in ("vbox", "hbox", "grid"):
                        continue
                    children = _b.getattr(parent, "children", ())
                    buttons = [(index, node, literal_language_button(node))
                        for index, node in _b.enumerate(children)]
                    buttons = [(index, node, result[1]) for index, node, result in buttons if result[0]]
                    # All language buttons must share the same native completion
                    # behavior; changing only the language must remain sufficient.
                    if not buttons or _b.len(_b.set(result[1] for index, node, result in buttons)) != 1:
                        continue
                    tail = buttons[0][2][1]
                    buttons = [(index, node, result[0]) for index, node, result in buttons]
                    if _b.len(buttons) < 2 or not _b.any(language is None for index, node, language in buttons):
                        continue
                    first, last = buttons[0][0], buttons[-1][0]
                    if last - first + 1 != _b.len(buttons):
                        continue
                    present = _b.set(language for index, node, language in buttons)
                    missing = [language for language in available() if language not in present]
                    if layout == "grid":
                        # Fill existing free cells only. Growing a fixed grid can
                        # overflow the game's viewport or reorder other controls.
                        try:
                            dimensions = [_ast.literal_eval(value) for value in parent.positional]
                        except (ValueError, SyntaxError):
                            continue
                        if (_b.len(dimensions) != 2 or _b.any(_b.type(value) is not _b.int or not 1 <= value <= 128 for value in dimensions)
                                or _b.len(children) != _b.len(buttons)
                                or _b.len(children) + _b.len(missing) > dimensions[0] * dimensions[1]):
                            continue
                    additions = []
                    for language in missing:
                        clone = buttons[-1][1].copy(slast.NOT_CONST)
                        # copy() preserves serials; new siblings require distinct cache keys.
                        for descendant in walk_nodes(clone):
                            slast.SLNode.__init__(descendant, descendant.location)
                        clone.positional = [_b.repr(label(language))]
                        action = "Language(" + _b.repr(language) + ")"
                        if tail is not None:
                            action = "[" + ", ".join([action] + _b.list(tail)) + "]"
                        clone.keyword = [(key, action if key == "action" else value)
                            for key, value in clone.keyword]
                        additions.append(clone)
                    if additions:
                        parent.children = _b.list(children[:last + 1]) + additions + _b.list(children[last + 1:])
                        count += 1
                return count

            def extend_iterable_language_picker(nodes):
                # Reviewed fixed-size phone picker. Only extend literal data;
                # its original Language action and separate OK remain native.
                config = _b.getattr(_r, "config", None)
                if (_b.getattr(config, "screen_width", None), _b.getattr(config, "screen_height", None)) != (600, 1000):
                    return 0
                count = 0
                for parent in nodes:
                    if (native_widget_kind(parent) != "hbox"
                            or _b.getattr(parent, "variable", None) is not None
                            or _b.getattr(parent, "atl_transform", None) is not None
                            or _b.getattr(parent, "positional", ())
                            or _b.getattr(parent, "default_keywords", {}) != {"layout": "horizontal"}
                            or _b.getattr(parent, "keyword", ()) != [("spacing", "12")]):
                        continue
                    children = _b.getattr(parent, "children", ())
                    if _b.len(children) != 1 or _b.type(children[0]).__name__ != "SLFor":
                        continue
                    loop = children[0]
                    if (_b.getattr(loop, "variable", None) != "_sl2_i"
                            or _b.getattr(loop, "index_expression", None) is not None
                            or _b.getattr(loop, "keyword", ())
                            or _b.getattr(loop, "atl_transform", None) is not None):
                        continue
                    try:
                        pairs = _ast.literal_eval(loop.expression)
                    except (TypeError, ValueError, SyntaxError):
                        continue
                    if (not language_pairs(pairs) or _b.len(pairs) != 2
                            or not _b.any(language is None for caption, language in pairs)
                            or _b.len(_b.set(language for caption, language in pairs)) != 2):
                        continue
                    body = _b.getattr(loop, "children", ())
                    if (_b.len(body) != 2 or _b.type(body[0]).__name__ != "SLPython"
                            or _b.type(body[1]).__name__ != "SLDisplayable"):
                        continue
                    code = _b.getattr(body[0], "code", None)
                    try:
                        unpack = _ast.parse(_b.getattr(code, "source", ""), mode="exec").body
                    except (TypeError, ValueError, SyntaxError):
                        continue
                    if (_b.len(unpack) != 1 or not _b.isinstance(unpack[0], _ast.Assign)
                            or _b.len(unpack[0].targets) != 1
                            or not _b.isinstance(unpack[0].targets[0], _ast.Tuple)
                            or _b.len(unpack[0].targets[0].elts) != 2
                            or not _b.all(_b.isinstance(item, _ast.Name) for item in unpack[0].targets[0].elts)
                            or [item.id for item in unpack[0].targets[0].elts] != ["lbl", "lang"]
                            or not _b.isinstance(unpack[0].value, _ast.Name)
                            or unpack[0].value.id != loop.variable
                            or _b.getattr(code, "mode", "exec") != "exec"):
                        continue
                    button = body[1]
                    labels = _b.getattr(button, "children", ())
                    if (_b.getattr(button, "displayable", None) is not _r.display.behavior.Button
                            or _b.len(labels) != 1 or _b.type(labels[0]).__name__ != "SLDisplayable"
                            or _b.getattr(button, "positional", ())
                            or _b.getattr(button, "default_keywords", {})):
                        continue
                    text = labels[0]
                    if (_b.getattr(text, "displayable", None) is not _r.text.text.Text
                            or _b.getattr(text, "children", ())
                            or _b.getattr(text, "positional", ()) != ["lbl"]
                            or _b.getattr(text, "default_keywords", {})
                            or _b.any(_b.getattr(node, "atl_transform", None) is not None
                                or _b.getattr(node, "variable", None) is not None for node in (button, text))):
                        continue
                    button_keywords = _b.getattr(button, "keyword", ())
                    text_keywords = _b.getattr(text, "keyword", ())
                    if (_b.len(button_keywords) != 5 or _b.len(text_keywords) != 3
                            or _b.dict((key, compact(value)) for key, value in button_keywords) != {
                                "xsize": "244", "ysize": "56", "action": "Language(lang)",
                                "background": "rbox((C_ACCENTif_preferences.language==langelseC_SURFACE2),24)",
                                "hover_background": "rbox(C_ACCENT,24)"}
                            or _b.dict((key, compact(value)) for key, value in text_keywords) != {
                                "size": "22", "bold": "True", "align": "(0.5,0.5)"}):
                        continue
                    present = _b.set(language for caption, language in pairs)
                    missing = [language for language in available() if language not in present]
                    # Three vertical 244x56 buttons occupy 244x192, within the
                    # audited 500-wide/600x1000 phone. Do not grow an unknown list.
                    if _b.len(missing) != 1:
                        continue
                    language = missing[0]
                    caption = label(language).split(u"（翻译器）", 1)[0]
                    if not 1 <= _b.len(caption) <= 10:
                        continue
                    loop.expression = _b.repr(_b.tuple(pairs) + ((caption, language),))
                    # MultiBox defaults may be shared by sibling AST nodes.
                    defaults = _b.dict(parent.default_keywords)
                    defaults["layout"] = "vertical"
                    parent.default_keywords = defaults
                    count += 1
                return count

            def imagemap_asset_fallback(active, choices, candidate):
                # Only the translator's selected language may borrow a source branch.
                # Language selection, translated text and hotspot actions stay native.
                if active in choices or active not in asset_languages:
                    return False
                source = asset_languages[active]
                if source not in choices:
                    source = None if None in choices else source
                return source == candidate

            def imagemap_language_condition(expression):
                try:
                    node = _ast.parse(expression, mode="eval").body
                    if (not _b.isinstance(node, _ast.Compare) or _b.len(node.ops) != 1
                            or not _b.isinstance(node.ops[0], _ast.Eq)
                            or not _b.isinstance(node.left, _ast.Attribute) or node.left.attr != "language"
                            or not _b.isinstance(node.left.value, _ast.Name)
                            or node.left.value.id not in ("preferences", "_preferences")):
                        return None
                    language = _ast.literal_eval(node.comparators[0])
                    if language is not None and not _b.isinstance(language, text_types):
                        return None
                    return (node.left.value.id + ".language", language)
                except (TypeError, ValueError, SyntaxError):
                    return None

            def extend_imagemap_assets(nodes, slast):
                count = 0
                image_keys = _b.set(("ground", "idle", "hover", "selected_idle", "selected_hover", "insensitive"))
                for parent in nodes:
                    if (not _b.getattr(parent, "imagemap", False)
                            or _b.getattr(parent, "_lt_asset_fallback", False)
                            or _b.any(key in ("ground", "auto") for key, value in parent.keyword)):
                        continue
                    branches = []
                    rejected = False
                    for child in parent.children:
                        entries = _b.getattr(child, "entries", ())
                        if not _b.any(_b.getattr(block, "keyword", ()) for condition, block in entries):
                            continue
                        for condition, block in entries:
                            parsed = imagemap_language_condition(condition)
                            keywords = _b.getattr(block, "keyword", ())
                            if (parsed is None or not keywords or _b.getattr(block, "children", ())
                                    or _b.getattr(block, "atl_transform", None) is not None
                                    or _b.any(key not in image_keys for key, value in keywords)
                                    or "ground" not in _b.dict(keywords)):
                                rejected = True
                                break
                            try:
                                images = [_ast.literal_eval(value) for key, value in keywords]
                                if not _b.all(_b.isinstance(value, text_types) and _r.loader.loadable(value) for value in images):
                                    rejected = True
                                    break
                            except (TypeError, ValueError, SyntaxError):
                                rejected = True
                                break
                            branches.append((parsed, block))
                    if (rejected or not branches
                            or _b.len(_b.set(parsed[0] for parsed, block in branches)) != 1):
                        continue
                    choices = _b.tuple(parsed[1] for parsed, block in branches)
                    additions = []
                    for (variable, language), block in branches:
                        if language not in (None, "english", "en"):
                            continue
                        fallback = slast.SLIf(parent.location)
                        clone = block.copy(slast.NOT_CONST)
                        slast.SLNode.__init__(clone, clone.location)
                        condition = "_lt_native_languages.imagemap_asset_fallback(%s, %r, %r)" % (variable, choices, language)
                        fallback.entries = [(condition, clone)]
                        additions.append(fallback)
                    if additions:
                        parent.children = _b.list(parent.children) + additions
                        parent._lt_asset_fallback = True
                        count += 1
                return count

            def localized_constructor_signature(block):
                # Some older games gate object creation on the UI language.
                # Accept only paired constructors whose literal data is identical
                # except for display names/descriptions. Never evaluate game code.
                signature = []
                display_fields = ("name", "namer", "desc", "description", "title")
                for statement in block:
                    if (statement.__class__.__name__ != "Python" or _b.getattr(statement, "hide", False)
                            or _b.getattr(statement, "store", "store") != "store"):
                        return None
                    source = _b.getattr(_b.getattr(statement, "code", None), "source", None)
                    if not _b.isinstance(source, text_types):
                        return None
                    try:
                        body = _ast.parse(source).body
                        if _b.len(body) != 1 or not _b.isinstance(body[0], _ast.Assign):
                            return None
                        assignment = body[0]
                        value = assignment.value
                        if (_b.len(assignment.targets) != 1 or not _b.isinstance(assignment.targets[0], _ast.Name)
                                or not _b.isinstance(value, _ast.Call) or not _b.isinstance(value.func, _ast.Name)
                                or value.args or _b.getattr(value, "starargs", None) is not None
                                or _b.getattr(value, "kwargs", None) is not None):
                            return None
                        fields = []
                        localized = False
                        for keyword in value.keywords:
                            literal = _ast.literal_eval(keyword.value)
                            if keyword.arg is None:
                                return None
                            if keyword.arg in display_fields and _b.isinstance(literal, text_types):
                                fields.append((keyword.arg, "display_text"))
                                localized = True
                            else:
                                fields.append((keyword.arg, _ast.dump(keyword.value)))
                        if not localized:
                            return None
                        signature.append((assignment.targets[0].id, value.func.id, _b.tuple(fields)))
                    except (TypeError, ValueError, SyntaxError):
                        return None
                return _b.tuple(signature) if signature else None

            def extend_localized_initializers(nodes):
                count = 0
                seen = _b.set()
                for node in nodes:
                    if _b.id(node) in seen or node.__class__.__name__ != "If":
                        continue
                    seen.add(_b.id(node))
                    filename = _b.getattr(node, "filename", "").replace("\\", "/")
                    if (not filename.startswith("game/") or filename.startswith("game/tl/")
                            or "live_translator" in filename):
                        continue
                    entries = _b.getattr(node, "entries", ())
                    parsed = [imagemap_language_condition(condition) for condition, block in entries]
                    if (_b.len(entries) < 2 or _b.any(item is None for item in parsed)
                            or _b.len(_b.set(item[0] for item in parsed)) != 1):
                        continue
                    choices = _b.tuple(item[1] for item in parsed)
                    if None not in choices or _b.len(_b.set(choices)) != _b.len(choices):
                        continue
                    signatures = [localized_constructor_signature(block) for condition, block in entries]
                    if not signatures[0] or _b.any(value != signatures[0] for value in signatures):
                        continue
                    updated = []
                    for (condition, block), (variable, language) in _b.zip(entries, parsed):
                        if language in (None, "english", "en"):
                            condition = "(%s) or _lt_native_languages.imagemap_asset_fallback(%s, %r, %r)" % (
                                condition, variable, choices, language)
                        updated.append((condition, block))
                    # Keep every original node and next link. Constructors run only
                    # when the engine reaches this statement, including new games.
                    node.entries = updated
                    count += 1
                return count

            def install_native_controls():
                from renpy.sl2 import slast
                keys = _b.set()
                locations = _b.set()
                seen = _b.set()
                groups = 0
                imagemaps = 0
                arrow_type = None
                arrow_method = None
                for definition in _b.list(_r.display.screen.screens.values()):
                    root = _b.getattr(definition, "ast", None)
                    if root is None or _b.id(root) in seen:
                        continue
                    seen.add(_b.id(root))
                    nodes = _b.list(walk_nodes(root))
                    indexed = indexed_selector(root, nodes)
                    if indexed is not None:
                        node, arrow_type, arrow_method = indexed
                        keys.add(node_key(node))
                        locations.add(_b.tuple(root.location))
                    added = extend_button_groups(nodes, slast)
                    added += extend_iterable_language_picker(nodes)
                    assets = extend_imagemap_assets(nodes, slast)
                    if added or assets:
                        # Drop only this screen's analysis so an older .rpyb copy cannot
                        # hide the newly added native buttons. Game files stay untouched.
                        cache = _b.getattr(slast, "scache", None)
                        cache_key = (root.name, root.variant, root.location)
                        for name in ("const_analyzed", "not_const_analyzed"):
                            mapping = _b.getattr(cache, name, {})
                            mapping.pop(cache_key, None)
                        root.const_ast = None
                        root.not_const_ast = None
                        root.prepared = False
                        groups += added
                        imagemaps += assets
                if keys:
                    original = raw_method(slast.SLDefault.execute)
                    if not _b.getattr(original, "_lt_native_language_default", False):
                        slast.SLDefault.execute = make_language_default(original, keys)
                    if not _b.getattr(arrow_method, "_lt_native_language_arrow", False):
                        arrow_type.__call__ = make_language_arrow(arrow_method, locations)
                # Runtime capability only, never saved into persistent/player preferences.
                install_native_controls.status = "native_controls" if keys or groups else "unsupported_native_controls"
                _api.log("Live Translator language integration: %s; indexed=%d; button_groups=%d; imagemaps=%d" %
                    (install_native_controls.status, _b.len(keys), groups, imagemaps))

            def install_localized_initializers():
                nodes = _b.getattr(_r.game.script, "namemap", {}).values()
                count = extend_localized_initializers(nodes)
                _api.log("Live Translator language initialization: paired_constructors=%d" % count)

            def install_gui_asset_fallback():
                loader = _r.loader
                namespace = _b.globals()
                languages = managed_languages
                sources = asset_languages
                builtins = _b
                asset_text_types = text_types

                def original_function(hook):
                    owner = builtins.getattr(hook, "_lt_native_gui_hook", None)
                    return owner[1] if owner is not None and owner[0] is hook else hook

                previous_load = loader.load
                previous_loadable = loader.loadable
                existing = builtins.getattr(previous_load, "_lt_native_gui_hook", None)
                if existing is not None and existing[0] is previous_load and existing[2] is languages:
                    return
                original_load = original_function(previous_load)
                original_loadable = original_function(previous_loadable)

                def source_asset(name):
                    # Some builds retain loader functions while resetting the named
                    # store. Early bootstrap must use the native loader in that gap.
                    if (namespace.get("managed_languages") is not languages
                            or not builtins.isinstance(name, asset_text_types) or not name.startswith("gui/")):
                        return name
                    parts = name.split("/")
                    language_parts = builtins.set(part for part in parts if part in languages)
                    if builtins.len(language_parts) != 1 or "." in parts or ".." in parts:
                        return name
                    language = builtins.next(builtins.iter(language_parts))
                    source = sources.get(language)
                    if not source or source == language or original_loadable(name):
                        return name
                    # The requested path is authoritative even if an existing screen
                    # still owns its old local lang after a native language change.
                    candidate = "/".join(source if part == language else part for part in parts)
                    return candidate if original_loadable(candidate) else name

                def wrap(original):
                    @_functools.wraps(original)
                    def native_gui_asset(name, *args, **kwargs):
                        # Ren'Py 7 load(name, tl=True), Ren'Py 8 adds directory before tl.
                        # Preserve supplied arguments and leave directory-relative calls alone.
                        if not args and not kwargs.get("directory") and kwargs.get("tl", True):
                            name = source_asset(name)
                        return original(name, *args, **kwargs)
                    native_gui_asset._lt_native_gui_hook = (native_gui_asset, original, languages)
                    return native_gui_asset

                load = wrap(original_load)
                loadable = wrap(original_loadable)

                def remove_gui_asset_fallback():
                    if loader.load is load:
                        loader.load = original_load
                    if loader.loadable is loadable:
                        loader.loadable = original_loadable

                loader.load = load
                loader.loadable = loadable
                quit_callbacks = builtins.getattr(_r.config, "quit_callbacks", None)
                if quit_callbacks is not None:
                    quit_callbacks.append(remove_gui_asset_fallback)

            if apply_style_fonts not in _r.config.change_language_callbacks:
                _r.config.change_language_callbacks.append(apply_style_fonts)

        init 910 python in _lt_native_languages:
            prepare_font_inventory()
            install_font_resolver()
            install_native_controls()
            install_localized_initializers()
            install_gui_asset_fallback()
        """;
}
