namespace TranslatorLab.App;

internal static class RenPyStandaloneInterpolation
{
    internal const string Script = """
        # TranslatorLAB contributors. GPL-3.0-only. Standalone screen interpolation.
        init 915 python in _lt_native_languages:
            import re as _tl_re
            _tl_screen_choices = {}
            _tl_slot_name = _tl_re.compile(r"^[A-Za-z_][A-Za-z_0-9]*\Z")
            _tl_style = _tl_re.compile(r"\{(b|i|s|u|(?:color|outlinecolor)=#?[a-fA-F0-9]{3,8}|size=(?:%d|[+-]?[0-9]{1,3})|alpha=1(?:\.0{1,3})?)\}")

            def _tl_screen_value(substitute, template, name, language):
                # Keep the game's scope, formatting, and subsequent Text interpolation.
                # Translate only the string inside the tag pair, never store the result
                # in a game variable or change the native string table for other uses.
                if language in managed_languages:
                    value = _b.getattr(_s, name, None)
                    if _b.isinstance(value, text_types):
                        contextual = _tl_screen_choices.get(language, {}).get(value)
                        if contextual is not None:
                            return substitute(template, scope={name: contextual})
                        template = template.replace("[" + name + "]", "[" + name + "!t]")
                return substitute(template)

            def _tl_screen_expr(source):
                # Match only the simple whole-label rendering contract accepted by the
                # static reader. No evaluated store expressions or arbitrary callbacks.
                if (not _b.isinstance(source, text_types) or _b.len(source) > 1024
                        or not source.startswith("renpy.substitute(") or not source.endswith(")")):
                    return None
                try:
                    call = _ast.parse(source, mode="eval").body
                    if (not _b.isinstance(call, _ast.Call) or not _b.isinstance(call.func, _ast.Attribute)
                            or not _b.isinstance(call.func.value, _ast.Name) or call.func.value.id != "renpy"
                            or call.func.attr != "substitute" or _b.len(call.args) != 1 or call.keywords
                            or _b.getattr(call, "starargs", None) or _b.getattr(call, "kwargs", None)):
                        return None
                    arg = call.args[0]
                    size = None
                    if _b.isinstance(arg, _ast.BinOp):
                        if (not _b.isinstance(arg.op, _ast.Mod) or not _b.isinstance(arg.right, _ast.Name)
                                or not _tl_slot_name.match(arg.right.id)):
                            return None
                        size = arg.right.id
                        arg = arg.left
                    if _b.type(arg).__name__ not in ("Str", "Constant"):
                        return None
                    text = _ast.literal_eval(arg)
                    if (not _b.isinstance(text, text_types) or _b.len(text) > 512
                            or text.count("%") != (1 if size else 0) or (size and "{size=%d}" not in text)):
                        return None
                    inner = text
                    for depth in _b.range(12):
                        opening = _tl_style.match(inner)
                        if opening is None:
                            break
                        end = "{/" + opening.group(1).split("=")[0] + "}"
                        if not inner.endswith(end):
                            return None
                        inner = inner[opening.end():-_b.len(end)]
                    if (inner == text or not inner.startswith("[") or not inner.endswith("]")
                            or not _tl_slot_name.match(inner[1:-1])):
                        return None
                    expr = _b.repr(text) + (" % " + size if size else "")
                    return ("_lt_native_languages._tl_screen_value(renpy.substitute, " + expr
                            + ", " + _b.repr(inner[1:-1]) + ", _preferences.language)")
                except (SyntaxError, ValueError, TypeError, RuntimeError):
                    return None

            def _tl_install_interpolation():
                from renpy.sl2 import slast
                text_type = _r.text.text.Text
                if not managed_languages:
                    return
                for screen in _b.list(_r.display.screen.screens.values()):
                    root = _b.getattr(screen, "ast", None)
                    if root is None:
                        continue
                    changes = []
                    for node in walk_nodes(root):
                        if (_b.getattr(node, "displayable", None) is not text_type
                                or _b.len(_b.getattr(node, "positional", ())) != 1):
                            continue
                        replacement = _tl_screen_expr(node.positional[0])
                        if replacement is not None:
                            changes.append((node, replacement))
                    if not changes:
                        continue
                    key = (root.name, root.variant, root.location)
                    cache = _b.getattr(slast, "scache", None)
                    for prop in ("const_analyzed", "not_const_analyzed"):
                        _b.getattr(cache, prop, {}).pop(key, None)
                    root.const_ast = root.not_const_ast = None
                    root.prepared = False
                    for node, replacement in changes:
                        node.positional = [replacement]

            try:
                _tl_install_interpolation()
            except (AttributeError, ImportError, NameError, TypeError):
                # Unsupported screen implementations keep their original UI.
                pass
        """;
}
