# EN-CN Live Translator native language picker; managed support v1.
# Remove this file and matching language-registration files to remove the picker.
# Native Language actions preserve the player's normal Ren'Py language preference.

init -900 python in _lt_native_languages:
    try:
        import builtins as _b
    except ImportError:
        import __builtin__ as _b
    import renpy as _r
    import renpy.exports as _api
    import store as _s

    text_types = (_b.getattr(_b, "basestring", _b.str),)

    font = "fonts/live_translator/NotoSansCJKsc-Regular.otf"
    managed_languages = _b.set()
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
            if _b.isinstance(name, text_types)),
            key=lambda name: (names.get(name, name).lower(), name))

    def label(name):
        value = names.get(name, name)
        # Existing game-owned language IDs are untrusted display data, never text tags.
        return value.replace("[", "[[").replace("{", "{{")

    def entry_visible():
        return (_api.get_screen("preferences") is not None or _api.get_screen("main_menu") is not None) \
            and _api.get_screen("_lt_native_language_picker") is None and _b.bool(available())

    def panel_width():
        return _b.max(240, _b.min(660, _r.config.screen_width - 48))

    def list_height():
        return _b.max(120, _b.min(520, _r.config.screen_height - 210))

    def private_character(code):
        return 0xe000 <= code <= 0xf8ff or 0xf0000 <= code <= 0xffffd or 0x100000 <= code <= 0x10fffd

    class NativeFontGroup(_s.FontGroup):
        # Route only characters actually rendered; never allocate whole PUA maps.
        def __init__(self, original):
            _s.FontGroup.__init__(self)
            self.add(font, None, None)
            self.original = original
            self._lt_native_font = True

        def source_segments(self, private, text):
            if not private:
                yield font, text
            elif _b.isinstance(self.original, _s.FontGroup):
                for item in self.original.segment(text):
                    yield item
            else:
                yield self.original, text

        def segment(self, text):
            current = None
            pieces = []
            index = 0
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
                private = private_character(code)
                if current is not None and private != current:
                    for item in self.source_segments(current, u"".join(pieces)):
                        yield item
                    pieces = []
                current = private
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
        if not (_b.isinstance(original, text_types) or _b.isinstance(original, _s.FontGroup)):
            return original
        key = _b.id(original) if _b.isinstance(original, _s.FontGroup) else original
        if key in groups:
            return groups[key]
        group = NativeFontGroup(original)
        groups[key] = group
        return group

    def apply_gui_font():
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
        # deferred game style declarations before us. Original language is untouched.
        if _r.game.preferences.language not in managed_languages:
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

    def ensure_language_entry():
        # Ren'Py 7.4 has no always_shown_screens. Its game menus suppress
        # overlay_screens, so use the same callback mechanism as self-voicing.
        if _api.get_screen("_lt_native_language_entry") is None:
            _api.show_screen("_lt_native_language_entry")

    always_shown = _b.getattr(_r.config, "always_shown_screens", None)
    if always_shown is not None:
        if "_lt_native_language_entry" not in always_shown:
            always_shown.append("_lt_native_language_entry")
    elif ensure_language_entry not in _r.config.interact_callbacks:
        _r.config.interact_callbacks.append(ensure_language_entry)
    if apply_style_fonts not in _r.config.change_language_callbacks:
        _r.config.change_language_callbacks.append(apply_style_fonts)

screen _lt_native_language_entry():
    zorder 190
    if _lt_native_languages.entry_visible():
        textbutton "Language / 语言":
            style "lt_native_language_entry_button"
            text_style "lt_native_language_button_text"
            xalign 1.0
            yalign 0.0
            xoffset -24
            yoffset 20
            action Show("_lt_native_language_picker")

screen _lt_native_language_picker():
    modal True
    zorder 200
    key "game_menu" action Hide("_lt_native_language_picker")
    add Solid("#00000099")
    frame:
        style "lt_native_language_frame"
        xalign 0.5
        yalign 0.5
        xsize _lt_native_languages.panel_width()
        vbox:
            spacing 18
            xfill True
            text "Language / 语言" style "lt_native_language_heading"
            viewport:
                ymaximum _lt_native_languages.list_height()
                mousewheel True
                draggable True
                scrollbars "vertical"
                xfill True
                vbox:
                    spacing 8
                    xfill True
                    textbutton "Original / 原始语言":
                        style "lt_native_language_button"
                        text_style "lt_native_language_button_text"
                        action [Language(None), Hide("_lt_native_language_picker")]
                    for language in _lt_native_languages.available():
                        textbutton _lt_native_languages.label(language):
                            style "lt_native_language_button"
                            text_style "lt_native_language_button_text"
                            action [Language(language), Hide("_lt_native_language_picker")]
            textbutton "Close / 关闭":
                style "lt_native_language_button"
                text_style "lt_native_language_button_text"
                action Hide("_lt_native_language_picker")

style lt_native_language_frame is frame:
    background Solid("#20242efa")
    padding (26, 22)

style lt_native_language_heading is text:
    font "fonts/live_translator/NotoSansCJKsc-Regular.otf"
    color "#f2f5ff"
    size 28
    outlines []

style lt_native_language_button is button:
    xfill True
    padding (16, 10)
    background Solid("#2c3240")
    hover_background Solid("#3b4860")
    selected_background Solid("#304c73")

style lt_native_language_entry_button is lt_native_language_button:
    xfill False

style lt_native_language_button_text is button_text:
    font "fonts/live_translator/NotoSansCJKsc-Regular.otf"
    color "#e4e9f2"
    hover_color "#ffffff"
    selected_color "#92beff"
    size 23
    outlines []