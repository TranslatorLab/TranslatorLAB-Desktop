namespace TranslatorLab.App;

internal static class RenPyStandalonePreferences
{
    internal const string Script = """
        # TranslatorLAB contributors. GPL-3.0-only. Standalone native preferences.
        # Keep the shared support and shortcut files byte-compatible with older packs.
        init 905 python in _lt_native_languages:
            def _tl_literal_caption(node):
                args = _b.getattr(node, "positional", ())
                if _b.len(args) != 1:
                    return None
                try:
                    expr = _ast.parse(args[0], mode="eval").body
                    if (_b.isinstance(expr, _ast.Call) and _b.isinstance(expr.func, _ast.Name)
                            and expr.func.id == "_" and _b.len(expr.args) == 1 and not expr.keywords
                            and not _b.getattr(expr, "starargs", None) and not _b.getattr(expr, "kwargs", None)):
                        expr = expr.args[0]
                    return _ast.literal_eval(expr)
                except (SyntaxError, TypeError, ValueError):
                    return None

            def _tl_single_english_group(parent):
                if (native_widget_kind(parent) != "vbox" or _b.getattr(parent, "positional", ())
                        or _b.getattr(parent, "variable", None) is not None
                        or _b.getattr(parent, "atl_transform", None) is not None
                        or _b.list(parent.keyword) not in ([("style_prefix", '"radio"')], [("style_prefix", "'radio'")])
                        or _b.len(parent.children) != 2):
                    return False
                heading, button = parent.children
                if (_b.getattr(heading, "displayable", None) is not _r.ui._label
                        or _b.getattr(heading, "children", ()) or _b.getattr(heading, "keyword", ())
                        or _tl_literal_caption(heading) != "Language"
                        or _tl_literal_caption(button) != "English"
                        or _b.any(k not in ("action", "text_font") for k, v in _b.getattr(button, "keyword", ()))):
                    return False
                ok, result = literal_language_button(button)
                return ok and result in (("english", None), (None, None)) and result[0] == _r.config.language

            def _tl_respect_native_choice():
                # _init_language (startup, loading, replays) prioritizes config.language
                # over the engine's saved preference. Yield only to a matching installed
                # pack, never to an unknown preference or an environment override.
                config = _r.config
                if config.language not in ("english", None) or _os.environ.get("RENPY_LANGUAGE"):
                    return
                current = _r.game.preferences.language
                if current in available() and asset_languages.get(current) == "english":
                    config.language = None
                else:
                    config.language = "english"

            def _tl_extend_preferences(nodes, slast):
                if not nodes or _b.getattr(nodes[0], "name", None) != "preferences":
                    return 0
                groups = [node for node in nodes if _tl_single_english_group(node)]
                if _b.len(groups) != 1:
                    return 0
                parent = groups[0]
                original = parent.children[1]
                languages = [name for name in available() if asset_languages.get(name) == "english"]
                if not languages:
                    return 0
                captions = [label(name).split(u"（翻译器）", 1)[0] for name in languages]
                additions = []
                for language, caption in _b.zip(languages, captions):
                    if not caption or captions.count(caption) > 1 or caption == "English":
                        caption = label(language)
                    clone = original.copy(slast.NOT_CONST)
                    slast.SLNode.__init__(clone, clone.location)
                    clone.positional = [_b.repr(caption)]
                    # The game's Latin-only face cannot show the new name before selection.
                    clone.keyword = [("action", "Language(" + _b.repr(language) + ")"),
                        ("text_font", _b.repr(font))]
                    additions.append(clone)

                config = _r.config
                if config.language == "english":
                    callbacks = (config.start_callbacks, config.change_language_callbacks)
                    if "english" not in _api.known_languages():
                        # The source is native script text. Ren'Py disables Language("english")
                        # when no separate English translation exists. Keep its original action.
                        original.keyword = _b.list(original.keyword) + [("sensitive", "True")]
                    for hooks in callbacks:
                        if _tl_respect_native_choice not in hooks:
                            hooks.append(_tl_respect_native_choice)
                parent.children = _b.list(parent.children) + additions
                return 1

            def _tl_preferences_adapter(previous):
                def extend(nodes, slast):
                    count = previous(nodes, slast)
                    if count:
                        return count
                    try:
                        return _tl_extend_preferences(nodes, slast)
                    except (NameError, AttributeError, TypeError, ValueError, IndexError):
                        return 0
                return extend

            # Reuse the shared native install pass at 910, including its screen cache
            # invalidation. No game screen definitions or user save data are replaced.
            try:
                extend_button_groups = _tl_preferences_adapter(extend_button_groups)
            except NameError:
                pass
        """;
}
