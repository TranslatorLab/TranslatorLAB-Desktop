init 999 python hide:
    import ast
    import base64
    import functools
    import hashlib
    import json
    import os
    import re
    import select
    import socket
    import sys
    import threading
    import time
    import weakref

    # Use the interpreter's builtins, even if Python 2 has a backport installed.
    if sys.version_info[0] == 2:
        import __builtin__ as _lt_builtins
    else:
        import builtins as _lt_builtins

    _lt_python_dict = _lt_builtins.dict
    _lt_python_list = _lt_builtins.list
    _lt_python_set = _lt_builtins.set
    _lt_python_tuple = _lt_builtins.tuple
    _lt_int = _lt_builtins.int
    _lt_bool = _lt_builtins.bool

    try:
        import queue
    except ImportError:
        try:
            import Queue as queue
        except ImportError:
            # Some Ren'Py 6.99 distributions omit Queue from their stripped
            # Python 2 library. Only nonblocking FIFO operations are needed.
            import collections

            class _LtQueueModule(object):
                class Empty(Exception):
                    pass

                class Queue(object):
                    def __init__(self):
                        self._items = collections.deque()
                        self._lock = threading.Lock()

                    def put(self, item):
                        with self._lock:
                            self._items.append(item)

                    def get_nowait(self):
                        with self._lock:
                            if not self._items:
                                raise queue.Empty()
                            return self._items.popleft()

            queue = _LtQueueModule()

    try:
        _lt_text_types = (str, unicode)
        _lt_text = unicode
    except NameError:
        _lt_text_types = (str,)
        _lt_text = str

    try:
        _lt_integer_types = (int, long)
    except NameError:
        _lt_integer_types = (int,)

    _lt_cache_header = re.compile(
        r'^\s*\{\s*"version"\s*:\s*\d+\s*,\s*"revision"\s*:\s*(\d+)\s*,\s*"entries"\s*:')


    class _TranslatorLabBridge(object):
        """Ren'Py bridge for dialogue, menus, and visible Screen Language text."""

        def __init__(self):
            self.port = self._read_port()
            self._dialogue_destination = os.environ.pop("EN_CN_LT_DIALOGUE_TAB_UTF8", "")
            self._dialogue_job = None
            self.source_language = os.environ.get("EN_CN_LT_SOURCE_LANGUAGE", "en")
            self.auto_source = os.environ.get("EN_CN_LT_AUTO_SOURCE", "")
            self.planned_target = os.environ.get("EN_CN_LT_BUNDLED_TARGET")
            self.target_language = os.environ.get("EN_CN_LT_TARGET_LANGUAGE", "zh-CN")
            self.native_language = os.environ.get("EN_CN_LT_NATIVE_LANGUAGE", "")
            self.language_session_id = hashlib.sha256(os.urandom(32)).hexdigest()[:32]
            self.language_revision = 0
            self._native_language_observed = False
            self.source_renpy_language = os.environ.get("EN_CN_LT_SOURCE_RENPY_LANGUAGE", "")
            self.cache_path = self._read_cache_path()
            self.directory_mode = (
                os.environ.get("EN_CN_LT_DISCOVERY_MODE", "").lower() == "directory")
            self.local_translation = os.environ.get("EN_CN_LT_TRANSLATION_MODE", "").lower() == "offline"
            self.runtime_miss_path = (
                os.path.join(os.path.dirname(self.cache_path), "runtime-misses.tsv")
                if self.cache_path else "")
            self.runtime_source_path = (
                os.path.join(os.path.dirname(self.cache_path), "runtime-sources.tsv")
                if self.cache_path else "")
            self.runtime_progress_path = (
                os.path.join(os.path.dirname(self.cache_path), "runtime-progress.tsv")
                if self.cache_path else "")
            self.runtime_progress_limit = 4 * 1024 * 1024
            self.runtime_progress_lock = threading.Lock()
            self.runtime_progress_confirmed = False
            self.runtime_progress_error_reported = False
            self.runtime_miss_limit = 100000
            self.runtime_miss_keys = self._load_runtime_miss_keys()
            self.runtime_source_keys = self._load_runtime_source_keys()
            self.font = os.environ.get("EN_CN_LT_FONT", "")
            self.enabled = self.port is not None
            self.cache_poll_interval = 0.1 if self.local_translation else 0.5
            self.next_cache_poll = 0.0
            cache_snapshot = self._read_cache_snapshot()
            if cache_snapshot is None:
                self.cache = {}
                self.cache_state = None
                self.shared_ui_cache = {}
            else:
                self.cache, self.cache_state, self.shared_ui_cache = cache_snapshot
            self.literal_alias_cache = {}
            self.cache_by_text = self._build_cache_by_text(self.cache)
            self.outbound = queue.Queue()
            self.inbound = queue.Queue()
            self.sequence = 0
            self.stable_delay = 0.02 if self.local_translation else 0.1
            self.failed_retry_delay = 5.0
            self.capture_heartbeat_interval = 1.0
            self.capture_heartbeat_visible_ttl = 2.0
            self.capture_heartbeat_limit = 64
            self.background_batch_limit = 600
            self.background_refill_low_watermark = 450
            self.background_reanchor_node_limit = 1200
            self.metadata_path_limit = 256
            self.current_dialogue = None
            self.menu_depth = 0
            self.menu_waiting = {}
            self.menu_sources = {}
            self.called_choice_screen = None
            self.ui_bindings = {}
            self.ui_generations = {}
            self.ui_skipped_generations = {}
            self.ui_binding_limit = 4096
            self.ui_reported_keys = _lt_python_set()
            self.ui_apply_depth = 0
            self.ui_capture_depth = 0
            self.ui_text_original_set_text = None
            self.inflight = {}
            self.request_keys = {}
            self.request_entries = {}
            self.background_entries = []
            self.background_cursor = 0
            self.background_priority_entries = []
            self.background_priority_cursor = 0
            self.background_retry_keys = _lt_python_set()
            self.background_pending_ids = _lt_python_set()
            self.background_started = False
            self.script_nodes = None
            self.script_index_by_identity = None
            self.inactive_translation_nodes = _lt_python_set()
            self.thread = None

        @staticmethod
        def _read_port():
            try:
                value = int(os.environ.get("EN_CN_LT_PORT", ""))
                if 1 <= value <= 65535:
                    return value
            except Exception:
                pass
            return None

        @staticmethod
        def _read_cache_path():
            encoded = os.environ.get("EN_CN_LT_CACHE_PATH_UTF8", "")
            if encoded:
                try:
                    return base64.b64decode(encoded).decode("utf-8")
                except (TypeError, ValueError):
                    pass
            path = os.environ.get("EN_CN_LT_CACHE_PATH", "")
            if os.name == "nt" and sys.version_info[0] == 2 and isinstance(path, _lt_builtins.bytes):
                # A legacy launcher supplies ANSI bytes. Ren'Py 7 implicitly
                # decodes mixed byte/Unicode joins as UTF-8, corrupting this path.
                return path.decode("mbcs")
            return path

        def _cache_file_stamp(self):
            if not self.cache_path:
                return None
            try:
                info = os.stat(self.cache_path)
                modified = getattr(info, "st_mtime_ns", None)
                if modified is None:
                    modified = int(info.st_mtime * 1000000000)
                return (modified, info.st_size)
            except Exception:
                return None

        def _read_fast_cache_revision(self):
            try:
                with open(self.cache_path, "rb") as stream:
                    prefix = stream.read(256).decode("ascii", "ignore")
                match = _lt_cache_header.match(prefix)
                return match.group(1) if match is not None else None
            except Exception:
                return None

        def _read_cache_state(self):
            before = self._cache_file_stamp()
            if before is None:
                return None
            revision = self._read_fast_cache_revision()
            after = self._cache_file_stamp()
            return (after, revision) if before == after else None

        def _read_cache_snapshot(self):
            if not self.cache_path:
                return None
            try:
                before = self._read_cache_state()
                if before is None:
                    return None
                with open(self.cache_path, "rb") as stream:
                    payload = stream.read()
                after = self._read_cache_state()
                if before != after:
                    return None
                document = json.loads(payload.decode("utf-8"))
                if not isinstance(document, _lt_python_dict):
                    return None
                entries = document.get("entries", {})
                if not isinstance(entries, _lt_python_dict):
                    return None
                shared_ui = document.get("sharedUi", {})
                if not isinstance(shared_ui, _lt_python_dict):
                    return None
                if after[1] is not None:
                    revision = document.get("revision")
                    if (not isinstance(revision, _lt_integer_types)
                            or isinstance(revision, bool) or revision < 0
                            or _lt_text(revision) != after[1]):
                        return None
                # Only screen buttons declared by this catalog have a UI alias.
                # Rebuild from the authoritative menu value on every revision.
                buttons = document.get("interfaceMenus")
                if isinstance(buttons, _lt_python_list):
                    for key in buttons:
                        if not isinstance(key, _lt_text_types) or key not in entries:
                            continue
                        parts = key.split("\x1e")
                        if (len(parts) not in (4, 5) or parts[2] != "menu"
                                or parts[0] != self.source_language or parts[1] != self.target_language):
                            continue
                        if len(parts) == 5:
                            scope = self._decode_native_context(parts[3])
                            if scope is None or scope[1]:
                                continue
                        parts[2] = "ui"
                        ui = "\x1e".join(parts)
                        if ui not in entries:
                            entries[ui] = entries[key]
                            continue
                        qualities = document.get("qualities")
                        quality = qualities.get(ui) if isinstance(qualities, _lt_python_dict) else None
                        if (isinstance(quality, _lt_integer_types) and not isinstance(quality, bool)
                                and quality == 0 and self.target_language in ("zh-CN", "zh-TW")
                                and isinstance(entries[ui], _lt_text_types)
                                and isinstance(entries[key], _lt_text_types)
                                and re.search(r"[\u3400-\u9fff]", entries[key])
                                and entries[ui].replace(" ", "") == parts[-1].replace(" ", "")
                                and self._cache_interpolation_compatible(parts[-1], entries[key])):
                            entries[ui] = entries[key]
                return entries, after, shared_ui
            except Exception:
                return None

        def _load_cache(self):
            snapshot = self._read_cache_snapshot()
            return snapshot[0] if snapshot is not None else {}

        def _reload_cache_if_changed(self):
            if not self.directory_mode or not self.cache_path:
                return False
            now = self._clock()
            if now < self.next_cache_poll:
                return False
            self.next_cache_poll = now + self.cache_poll_interval
            observed = self._read_cache_state()
            if observed is None or observed == self.cache_state:
                return False
            snapshot = self._read_cache_snapshot()
            if snapshot is None or snapshot[1] == self.cache_state:
                return False
            entries, state, shared_ui = snapshot
            self.shared_ui_cache = shared_ui
            by_text = self._build_cache_by_text(entries)
            self.cache = entries
            self.cache_by_text = by_text
            self.cache_state = state
            return True

        def _build_cache_by_text(self, entries):
            result = {}
            groups = {}
            self.cache_fallback_groups = groups
            self._speaker_spellings = {}
            self._base_captions = {}
            if not isinstance(entries, _lt_python_dict):
                return result
            parsed = []
            # Only a matching translator-owned overlay may inherit exact,
            # unambiguous base-language captions. Never share UI or names.
            layer = self._native_source_layer()
            tag = {"zh-cn":"schinese", "zh-tw":"tchinese", "ja":"japanese"}.get(
                (self.target_language or "").lower().replace("_", "-"))
            inherit = tag and layer == "live_translator_" + tag + "_from_" + self.source_language.lower().replace("-", "_")
            for key, value in entries.items():
                if not isinstance(key, _lt_text_types) or not isinstance(value, _lt_text_types):
                    continue
                parts = key.split("\x1e")
                if (
                    len(parts) not in (4, 5)
                    or parts[0] != self.source_language
                    or parts[1] != self.target_language
                ):
                    continue
                if self._is_parse_report(parts[-1]):
                    continue
                if (inherit and len(parts) == 5 and parts[2] in ("menu", "dialogue")
                        and parts[3].startswith("renpy-native-v1::")):
                    identity = (parts[2], parts[-1])
                    if parts[3] != "renpy-native-v1::" or self._base_captions.get(identity, value) != value:
                        self._base_captions[identity] = None
                    else:
                        self._base_captions[identity] = value
                if (parts[2] != "shared_ui"
                        and not self._cache_context_in_native_scope(parts[3] if len(parts) == 5 else None)):
                    continue
                text = self._canonical_key_text(parts[-1])
                if not text:
                    continue
                # Shared words belong only to explicit UI lookups. In
                # particular, never expose them through the wildcard index.
                if parts[2] == "shared_ui":
                    continue
                if parts[2] == "name":
                    self._index_speaker_spelling(key, text, value)
                parsed.append((len(parts), parts[2], text, value))
                group = groups.setdefault(text, {}).setdefault(parts[2], {})
                group[key] = (len(parts), value)
            # A context-free directory-catalog entry is authoritative for
            # exact source text. Contextual entries fill only missing values.
            parsed = sorted(parsed, key=lambda item: item[0])
            for text, by_kind in groups.items():
                self._refresh_text_fallbacks(result, text, by_kind)
            # Ren'Py SL2 stores literal expressions such as '"Messages"' in
            # compiled AST pickles. Older catalogs translated those quotes as
            # part of the text, while Text.set_text receives just Messages.
            # Add a conservative, UI-only compatibility alias without
            # overriding a genuine unquoted cache entry.
            alias_candidates = {}
            for unused_length, kind, text, value in parsed:
                if (kind not in ("ui", "script") or len(text) < 2
                        or text[0] not in ("'", '"', "u", "U")
                        or result.get(kind + "\x1f" + text) != value):
                    continue
                alias = self._literal_alias(text, value)
                if alias is None:
                    continue
                decoded_text, decoded_value = alias
                decoded_text = self._canonical_key_text(decoded_text)
                if (not decoded_text
                        or self._canonical_key_text(decoded_value) == decoded_text):
                    continue
                alias_candidates.setdefault(decoded_text, _lt_python_set()).add(decoded_value)
            for decoded_text, values in alias_candidates.items():
                key = "ui\x1f" + decoded_text
                current = result.get(key)
                if (current is None
                        or self._canonical_key_text(current) == decoded_text):
                    if len(values) == 1:
                        result[key] = next(iter(values))
            outputs = _lt_python_set()
            for key, value in self.shared_ui_cache.items():
                if not isinstance(key, _lt_text_types) or not isinstance(value, _lt_text_types):
                    continue
                parts = key.split("\x1e")
                if (len(parts) != 4 or parts[0] != self.source_language
                        or parts[1] != self.target_language or parts[2] != "shared_ui"):
                    continue
                canonical_value = self._canonical_key_text(value)
                if canonical_value:
                    outputs.add(canonical_value)
                    outputs.add(re.sub(r"\{[^{}\r\n]*\}", "", canonical_value).strip())
            for key, value in result.items():
                source = key.split("\x1f", 1)[1]
                canonical_value = self._canonical_key_text(value)
                if canonical_value and canonical_value != source:
                    outputs.add(canonical_value)
                    outputs.add(re.sub(r"\{[^{}\r\n]*\}", "", canonical_value).strip())
            # Exact contextual translations still count as outputs even when
            # an ambiguous source is intentionally absent from the fallback map.
            for unused_length, unused_kind, source, value in parsed:
                canonical_value = self._canonical_key_text(value)
                if canonical_value and canonical_value != source:
                    outputs.add(canonical_value)
                    outputs.add(re.sub(r"\{[^{}\r\n]*\}", "", canonical_value).strip())
            self.ui_translation_outputs = outputs
            templates = []
            template_sources = _lt_python_set()
            for unused_length, kind, source, value in parsed:
                if (kind != "ui" or source in template_sources
                        or len(templates) >= 4096
                        or result.get("ui\x1f" + source) != value):
                    continue
                compiled = self._compile_ui_numeric_template(source, value)
                if compiled is None:
                    continue
                template_sources.add(source)
                templates.append(compiled)
            self.ui_numeric_templates = templates
            # Percent fields are expanded by the game before Text sees the
            # label. Only index unanimous UI entries in this language layer.
            # Disable overflowing buckets instead of accepting a partial match.
            buckets = {}
            count = 0
            for key, value in result.items():
                if not key.startswith("ui\x1f") or "%" not in key:
                    continue
                source = key[3:]
                if len(source) > 384:
                    continue
                prefix = re.match(r"[^%0-9]*", source).group(0)
                if prefix in buckets and buckets[prefix] is None:
                    continue
                compiled = self._compile_percent_ui(source, value)
                if compiled is None:
                    continue
                bucket = buckets.setdefault(prefix, [])
                if len(bucket) >= 64:
                    buckets[prefix] = None
                    continue
                count += 1
                if count > 1024:
                    buckets = {}
                    break
                bucket.append(compiled)
            self.ui_percent_templates = buckets
            return result

        @staticmethod
        def _refresh_text_fallbacks(result, text, by_kind):
            all_values = _lt_python_set()
            for kind, candidates in by_kind.items():
                legacy = _lt_python_set(value for length, value in candidates.values() if length == 4)
                values = _lt_python_set(value for length, value in candidates.values())
                if kind != "name":
                    all_values.update(values)
                accepted = legacy if legacy else values
                key = kind + "\x1f" + text
                result.pop(key, None)
                if len(accepted) == 1:
                    result[key] = next(iter(accepted))
            wildcard = "*\x1f" + text
            result.pop(wildcard, None)
            if len(all_values) == 1:
                result[wildcard] = next(iter(all_values))

        def _literal_alias(self, text, value):
            key = (text, value)
            if key in self.literal_alias_cache:
                return self.literal_alias_cache[key]
            decoded_text = self._literal_text(text)
            decoded_value = (
                self._literal_translation(value)
                if decoded_text is not None else None)
            result = (
                (decoded_text, decoded_value)
                if decoded_text is not None and decoded_value is not None else None)
            if len(self.literal_alias_cache) < self.runtime_miss_limit:
                self.literal_alias_cache[key] = result
            return result

        @staticmethod
        def _literal_text(value):
            if not isinstance(value, _lt_text_types):
                return None
            value = value.strip()
            if len(value) < 2 or value[0] not in ("'", '"', "u", "U", "r", "R"):
                return None
            try:
                decoded = (
                    json.loads(value)
                    if value[0] == '"' and value[-1] == '"'
                    else ast.literal_eval(value))
                return decoded if isinstance(decoded, _lt_text_types) else None
            except Exception:
                return None

        @staticmethod
        def _literal_translation(value):
            decoded = _TranslatorLabBridge._literal_text(value)
            if decoded is not None:
                return decoded
            if not isinstance(value, _lt_text_types):
                return None
            value = value.strip()
            if (len(value) >= 2
                    and ((value[0] == u"\u201c" and value[-1] == u"\u201d")
                         or (value[0] == u"\u2018" and value[-1] == u"\u2019"))):
                value = value[1:-1].strip()
            return value if re.search(u"[\u3400-\u9fff]", value) else None

        @staticmethod
        def _canonical_key_text(value):
            if not isinstance(value, _lt_text_types):
                return value
            return value.replace("\r\n", "\n").replace("\r", "\n").strip()

        @staticmethod
        def _native_source_layer():
            preferences = getattr(getattr(globals().get("renpy"), "game", None), "preferences", None)
            if preferences is None or not hasattr(preferences, "language"):
                return None
            language = preferences.language or ""
            return language if isinstance(language, _lt_text_types) else None

        @staticmethod
        def _decode_native_context(context):
            if not isinstance(context, _lt_text_types) or not context.startswith("renpy-native-v1:"):
                return None
            try:
                unused_prefix, language_encoded, original_encoded = context.split(":", 2)
                language = base64.b64decode(language_encoded.encode("ascii")).decode("utf-8")
                original = base64.b64decode(original_encoded.encode("ascii")).decode("utf-8")
                if (base64.b64encode(language.encode("utf-8")).decode("ascii") != language_encoded
                        or base64.b64encode(original.encode("utf-8")).decode("ascii") != original_encoded):
                    return None
                return language, original
            except Exception:
                return None

        def _native_context(self, context=None, name=False):
            layer = self._native_source_layer()
            decoded = self._decode_native_context(context)
            if decoded is not None:
                if not name:
                    return context
                layer, context = decoded[0], ""
            elif layer is None:
                return None if name else context
            original = "" if name else self._canonical_key_text(context) or ""
            language = base64.b64encode(layer.encode("utf-8")).decode("ascii")
            original_encoded = base64.b64encode(original.encode("utf-8")).decode("ascii")
            result = "renpy-native-v1:" + language + ":" + original_encoded
            if len(result) > 2048:
                original = "context-sha256:" + hashlib.sha256(original.encode("utf-8")).hexdigest()
                result = "renpy-native-v1:" + language + ":" + base64.b64encode(original.encode("utf-8")).decode("ascii")
            return result

        def _cache_context_in_native_scope(self, context):
            layer = self._native_source_layer()
            decoded = self._decode_native_context(context)
            if layer is None:
                return decoded is None
            return decoded is not None and decoded[0] == layer

        def _cache_key(self, kind, text, context=None):
            text = self._canonical_key_text(text)
            context = self._canonical_key_text(context)
            if kind != "shared_ui":
                context = self._native_context(context, name=isinstance(kind, _lt_text_types) and kind.lower() == "name")
            if isinstance(context, _lt_text_types) and context:
                return "\x1e".join((
                    self.source_language,
                    self.target_language,
                    kind,
                    context,
                    text,
                ))
            return "\x1e".join((self.source_language, self.target_language, kind, text))

        @staticmethod
        def _simple_speaker_spelling(text):
            # No case folding of markup, expressions or multi-character
            # expansions. A styled speaker will try its plain label separately.
            return (isinstance(text, _lt_text_types) and 0 < len(text) <= 96
                    and any(c.isalpha() for c in text)
                    and all(c.isalnum() or c in u" -'\u2019.\u00b7\u30fb" for c in text))

        def _speaker_spelling_key(self, key, text):
            if not self._simple_speaker_spelling(text) or u"\u0131" in text:
                return None
            folded = text.upper()
            if len(folded) != len(text):
                return None
            # Keep the exact source/target pair and native layer, including
            # case-sensitive Base64. Never expose names to the wildcard index.
            return key.rsplit("\x1e", 1)[0], folded

        def _index_speaker_spelling(self, key, text, value):
            identity = self._speaker_spelling_key(key, text)
            if identity is not None:
                self._speaker_spellings.setdefault(identity, {})[key] = value

        def _cached(self, kind, text, context=None):
            if self._is_parse_report(text):
                return None
            try:
                self._report_native_language_state()
                if not self._cache_context_in_native_scope(self._native_context(context)):
                    return None
                key = self._cache_key(kind, text, context)
                value = self.cache.get(key)
                if not value and context:
                    value = self.cache.get(self._cache_key(kind, text))
                canonical = self._canonical_key_text(text)
                if not value:
                    value = self.cache_by_text.get(kind + "\x1f" + canonical)
                    # Keep unanimous independent contexts and explicit global
                    # entries, but don't infer a branch from one other choice.
                    if value and kind == "menu" and context and context != self._native_context():
                        if len(self.cache_fallback_groups.get(canonical, {}).get("menu", {})) < 2:
                            value = None
                if not value and kind == "name":
                    identity = self._speaker_spelling_key(key, canonical)
                    spellings = self._speaker_spellings.get(identity)
                    if spellings:
                        values = _lt_python_set(spellings.values())
                        if len(values) == 1:
                            candidate = next(iter(values))
                            if self._simple_speaker_spelling(candidate):
                                value = candidate
                if not value and kind not in ("name", "menu"):
                    value = self.cache_by_text.get("*\x1f" + canonical)
                if not value and kind in ("menu", "dialogue"):
                    value = getattr(self, "_base_captions", {}).get((kind, canonical))
                return value if self._cache_interpolation_compatible(text, value) else None
            except Exception:
                return None

        def _cached_shared_ui(self, text):
            canonical = self._canonical_key_text(text)
            if not isinstance(canonical, _lt_text_types) or not canonical:
                return None
            value = self.shared_ui_cache.get(self._cache_key("shared_ui", canonical.lower()))
            return value if self._cache_interpolation_compatible(text, value) else None

        def _cache_interpolation_compatible(self, source, translation):
            if (not isinstance(translation, _lt_text_types) or not translation
                    or self._ui_time_format(source)):
                return False
            source_signature = self._native_interpolation_signature(source)
            if source_signature is None or source_signature != self._native_interpolation_signature(translation):
                return False
            if "{" not in source and "{" not in translation:
                return True
            # Owned cache data can outlive the process that admitted it. Check
            # tags again here without changing the game's own translations.
            expected, actual = [], []
            return (self._fallback_interpolation_signature(source, expected) is not None
                    and self._fallback_interpolation_signature(translation, actual) is not None
                    and expected == actual)

        @staticmethod
        def _system_menu_active():
            # Ren'Py "menu" is normally a story choice. Only named system screens qualify.
            try:
                screen = renpy.display.screen.current_screen()
                name = getattr(getattr(screen, "screen", None), "name", None)
                if isinstance(name, (tuple, list)) and name:
                    name = name[0]
                return name in ("main_menu", "navigation", "quick_menu", "preferences", "save", "load")
            except Exception:
                return False

        def _cached_ui(self, text, system_menu=False):
            """UI text never falls through to a dialogue/menu translation."""
            if self._is_parse_report(text):
                return None
            try:
                self._report_native_language_state()
                canonical = self._canonical_key_text(text)
                shared = self._cached_shared_ui(canonical) if system_menu else None
                if shared:
                    return shared
                value = self.cache.get(self._cache_key("ui", text))
                if (isinstance(value, _lt_text_types)
                        and self._canonical_key_text(value) == canonical):
                    value = None
                if not value:
                    value = self.cache_by_text.get("ui\x1f" + canonical)
                if (isinstance(value, _lt_text_types) and value
                        and self._canonical_key_text(value) != canonical
                        and self._cache_interpolation_compatible(text, value)):
                    return value

                value = self._cached_ui_numeric(canonical)
                if value is not None and self._cache_interpolation_compatible(text, value):
                    return value

                # Phone dialogue frequently wraps an otherwise identical
                # catalog string in presentation-only Ren'Py tags at display
                # time. Reuse the plain UI translation and restore the exact
                # outer wrappers; never cross into dialogue/menu cache kinds.
                alias = self._ui_outer_style_alias(canonical)
                if alias is None:
                    return None
                inner, prefix, suffix = alias
                value = self._cached_shared_ui(inner) if system_menu else None
                if not value:
                    value = self.cache.get(self._cache_key("ui", inner))
                if not value:
                    value = self.cache_by_text.get("ui\x1f" + inner)
                if not value:
                    value = self._cached_ui_numeric(inner)
                if (not isinstance(value, _lt_text_types) or not value
                        or self._canonical_key_text(value) == inner
                        or not self._cache_interpolation_compatible(inner, value)
                        or self._ui_tag_signature(inner)
                           != self._ui_tag_signature(value)):
                    return None
                return prefix + value + suffix
            except Exception:
                return None

        @staticmethod
        def _parse_ui_numeric_template(value):
            try:
                if (not isinstance(value, _lt_text_types) or not value
                        or len(value) > 50000):
                    return None
                parts = []
                literal = []
                indices = _lt_python_set()
                index = 0
                previous_placeholder = False
                while index < len(value):
                    character = value[index]
                    if character == "{" and index + 1 < len(value):
                        if value[index + 1] == "{":
                            literal.append("{")
                            index += 2
                            previous_placeholder = False
                            continue
                        match = re.match(r"\{([0-9]+)\}", value[index:])
                        if match is None or previous_placeholder:
                            return None
                        if literal:
                            parts.append((False, "".join(literal)))
                            literal = []
                        placeholder = _lt_int(match.group(1))
                        if placeholder > 31:
                            return None
                        parts.append((True, placeholder))
                        indices.add(placeholder)
                        index += len(match.group(0))
                        previous_placeholder = True
                        continue
                    if character == "}":
                        if index + 1 >= len(value) or value[index + 1] != "}":
                            return None
                        literal.append("}")
                        index += 2
                        previous_placeholder = False
                        continue
                    literal.append(character)
                    index += 1
                    previous_placeholder = False
                if literal:
                    parts.append((False, "".join(literal)))
                if (not indices or indices
                        != _lt_python_set(range(max(indices) + 1))):
                    return None
                return parts, indices
            except Exception:
                return None

        @classmethod
        def _compile_ui_numeric_template(cls, source, translation):
            try:
                # FilePageNameInputValue and similar screens format a single
                # anonymous Python field before passing the result to Text.
                # Accept only a plain labelled numeric slot, never execute
                # format strings or treat Ren'Py markup as a field.
                if "{}" in source or "{}" in translation:
                    for label in (source, translation):
                        if (label.count("{}") != 1 or label.count("{") != 1
                                or label.count("}") != 1 or "[" in label or "]" in label
                                or not any(ch.isalpha() for ch in label)):
                            return None
                    source = source.replace("{}", "{0}")
                    translation = translation.replace("{}", "{0}")
                source_parsed = cls._parse_ui_numeric_template(source)
                translation_parsed = cls._parse_ui_numeric_template(translation)
                if source_parsed is None or translation_parsed is None:
                    return None
                source_parts, source_indices = source_parsed
                translation_parts, translation_indices = translation_parsed
                if source_indices != translation_indices:
                    return None
                pattern = ["^"]
                captured = _lt_python_set()
                for is_placeholder, value in source_parts:
                    if not is_placeholder:
                        pattern.append(re.escape(value))
                    elif value in captured:
                        pattern.append("(?P=p" + _lt_builtins.str(value) + ")")
                    else:
                        pattern.append(
                            "(?P<p" + _lt_builtins.str(value) + ">[0-9]+)")
                        captured.add(value)
                pattern.append("$")
                return (
                    re.compile("".join(pattern), re.S),
                    translation_parts,
                    max(source_indices) + 1,
                )
            except Exception:
                return None

        @staticmethod
        def _ui_time_format(text):
            # FileTime takes strftime, not printf. Older caches can contain
            # damaged directives. Keep complete format strings engine-owned.
            if not isinstance(text, _lt_text_types) or "%" not in text or len(text) > 384:
                return False
            text = re.sub(r"\{#file_time\}", "", text)
            return (re.search(r"%[-_0#]?[aAbBHIjmMpSUwWxXyYzZ]", text) is not None
                    and not re.sub(r"%[-_0#]?[aAbBcdHIjmMpSUwWxXyYzZ%]|[^\w%]", "", text))

        @classmethod
        def _compile_percent_ui(cls, source, translation):
            # Never invoke interpolation, format strings or expressions.
            # Literal runs must retain the same tags and fixed numbers on
            # each side of every field. No captures inside markup.
            if (not isinstance(source, _lt_text_types) or not isinstance(translation, _lt_text_types)
                    or source == translation or len(source) > 384 or len(translation) > 512
                    or source.count("%") > 4 or cls._ui_time_format(source)
                    or not any(c.isalpha() for c in re.sub(r"\{[^{}]*\}|%[ds]", "", source))):
                return None
            parts = []
            for value in (source, translation):
                if re.search(r"[\[\]\x00\r\n]|%(?![ds])|%[ds][0-9]*%[ds]", value):
                    return None
                tokens = re.split(r"(%[ds])", value)
                static = tokens[::2]
                if any(cls._ui_tag_signature(piece) is None
                       or re.search(r"\{(?!/?(?:size|color|b|i|u)(?:=[^{}%]+)?\})", piece)
                       for piece in static):
                    return None
                parts.append(tokens)
            src, dst = parts
            if len(src) < 3 or src[1::2] != dst[1::2]:
                return None
            for a, b in zip(src[::2], dst[::2]):
                if re.findall(r"\{[^{}]*\}|[0-9]+", a) != re.findall(r"\{[^{}]*\}|[0-9]+", b):
                    return None
            # Restrict text slots to HH:MM, or a final billing label within
            # a styled pair of amounts. Do not infer an arbitrary message.
            billing = (src[1::2] == ["%d", "%d", "%s"]
                       and re.match(r"^ ([A-Z]{2,3}) \{", src[2]) is not None
                       and src[4] == " " + src[2].split(" ")[1] + " "
                       and src[6].startswith("{/"))
            if billing:
                unit = src[2].split(" ")[1]
                if any(a.count(unit) != b.count(unit) for a, b in zip(src[::2], dst[::2])):
                    return None
            pattern = [r"\A"]
            for i, token in enumerate(src):
                if i % 2 == 0:
                    pattern.append(re.escape(token))
                elif token == "%d":
                    pattern.append(r"([0-9]{1,12})")
                elif billing:
                    pattern.append(r"(rent|due)")
                else:
                    pattern.append(r"((?:[01][0-9]|2[0-3]):[0-5][0-9])")
            pattern.append(r"\Z")
            return re.compile("".join(pattern)), dst

        def _cached_ui_numeric(self, text):
            try:
                candidate = None
                if len(text) <= 512:
                    prefix = re.match(r"[^0-9]*", text).group(0)
                    for pattern, parts in (getattr(self, "ui_percent_templates", {}).get(prefix) or ()):
                        match = pattern.match(text)
                        if match is None:
                            continue
                        result = parts[:]
                        result[1::2] = match.groups()
                        value = "".join(result)
                        if candidate is not None and candidate != value:
                            return None
                        candidate = value
                for pattern, translation_parts, capture_count in getattr(
                        self, "ui_numeric_templates", ()):
                    match = pattern.match(text)
                    if match is None:
                        continue
                    captures = [
                        match.group("p" + _lt_builtins.str(index))
                        for index in range(capture_count)
                    ]
                    output = []
                    for is_placeholder, value in translation_parts:
                        output.append(captures[value] if is_placeholder else value)
                    result = "".join(output)
                    if self._canonical_key_text(result) != text:
                        if candidate is not None and candidate != result:
                            return None
                        return result
                return candidate if candidate != text else None
            except Exception:
                return None

        @staticmethod
        def _ui_outer_style_alias(text):
            try:
                remaining = text
                prefix = ""
                suffix = ""
                opening = re.compile(
                    r"^\{(b|i|u|s|color|font|size|outlinecolor)"
                    r"(?:=[^{}\r\n]+)?\}", re.I)
                while True:
                    match = opening.match(remaining)
                    if match is None:
                        break
                    closing = "{/" + match.group(1) + "}"
                    if not remaining.lower().endswith(closing.lower()):
                        break
                    end = len(remaining) - len(closing)
                    inner = remaining[match.end():end]
                    if not inner:
                        break
                    prefix += match.group(0)
                    suffix = remaining[end:] + suffix
                    remaining = inner
                if not prefix or not remaining.strip():
                    return None
                return remaining, prefix, suffix
            except Exception:
                return None

        def _store_cached(self, kind, text, translation, context=None):
            try:
                self._report_native_language_state()
                if kind == "shared_ui":
                    # Shared entries are installed by the controller, never
                    # learned from a provider response or contextual text.
                    return
                if not self._cache_interpolation_compatible(text, translation):
                    return
                key = self._cache_key(kind, text, context)
                self.cache[key] = translation
                parts = key.split("\x1e")
                if not self._cache_context_in_native_scope(parts[3] if len(parts) == 5 else None):
                    return
                canonical = self._canonical_key_text(text)
                if kind in ("ui", "script") or not hasattr(self, "cache_fallback_groups"):
                    # Keep quoted UI aliases and numeric templates subject to
                    # the same conflict rules after a live response.
                    self.cache_by_text = self._build_cache_by_text(self.cache)
                else:
                    by_kind = self.cache_fallback_groups.setdefault(canonical, {})
                    by_kind.setdefault(kind, {})[key] = (len(key.split("\x1e")), translation)
                    self._refresh_text_fallbacks(self.cache_by_text, canonical, by_kind)
                    if kind == "name":
                        self._index_speaker_spelling(key, canonical, translation)
                output = self._canonical_key_text(translation)
                if output and output != canonical:
                    self.ui_translation_outputs.add(output)
                    self.ui_translation_outputs.add(
                        re.sub(r"\{[^{}\r\n]*\}", "", output).strip())
            except Exception:
                pass

        def _load_runtime_miss_keys(self):
            result = _lt_python_set()
            if not self.directory_mode or not self.runtime_miss_path:
                return result
            try:
                with open(self.runtime_miss_path, "rb") as stream:
                    for raw_line in stream:
                        if len(result) >= self.runtime_miss_limit:
                            break
                        parts = raw_line.rstrip(b"\r\n").split(b"\t", 2)
                        if len(parts) < 2:
                            continue
                        kind = parts[0].decode("ascii")
                        text = base64.b64decode(parts[1]).decode("utf-8")
                        text = self._canonical_key_text(text)
                        if kind and text:
                            result.add(kind + "\x1f" + text)
            except Exception:
                pass
            return result

        def _record_runtime_miss(self, kind, text, source):
            if not self.directory_mode or not self.runtime_miss_path:
                return
            text = self._canonical_key_text(text)
            if not isinstance(text, _lt_text_types) or not text or len(text) > 50000:
                return
            key = kind + "\x1f" + text
            if (
                key in self.runtime_miss_keys
                or len(self.runtime_miss_keys) >= self.runtime_miss_limit
            ):
                return
            self.runtime_miss_keys.add(key)
            try:
                encoded = base64.b64encode(text.encode("utf-8"))
                if not isinstance(encoded, _lt_text_types):
                    encoded = encoded.decode("ascii")
                source = (source or "renpy-runtime").replace("\t", " ").replace("\r", " ").replace("\n", " ")
                line = (kind + "\t" + encoded + "\t" + source + "\n").encode("utf-8")
                with open(self.runtime_miss_path, "ab") as stream:
                    stream.write(line)
            except Exception:
                pass

        def _load_runtime_source_keys(self):
            result = _lt_python_set()
            if not self.directory_mode or not self.runtime_source_path:
                return result
            try:
                with open(self.runtime_source_path, "rb") as stream:
                    for raw_line in stream:
                        if len(result) >= self.runtime_miss_limit:
                            break
                        encoded = raw_line.rstrip(b"\r\n")
                        if not encoded:
                            continue
                        source = base64.b64decode(encoded).decode("utf-8")
                        source_file = self._ui_source_file(source)
                        if source_file:
                            result.add(source_file.lower())
            except Exception:
                pass
            return result

        def _record_runtime_source(self, source):
            if not self.directory_mode or not self.runtime_source_path:
                return
            source_file = self._ui_source_file(source)
            if source_file is None:
                return
            key = source_file.lower()
            if (
                key in self.runtime_source_keys
                or len(self.runtime_source_keys) >= self.runtime_miss_limit
            ):
                return
            self.runtime_source_keys.add(key)
            try:
                encoded = base64.b64encode(source.encode("utf-8"))
                if not isinstance(encoded, _lt_text_types):
                    encoded = encoded.decode("ascii")
                with open(self.runtime_source_path, "ab") as stream:
                    stream.write((encoded + "\n").encode("ascii"))
            except Exception:
                pass

        def _record_runtime_progress(self, kind, text, context=None, location=None):
            self._report_native_language_state()
            if not self.directory_mode or not self.runtime_progress_path:
                return False
            if kind not in ("dialogue", "menu", "ui", "name"):
                return False
            text = self._canonical_key_text(text)
            context = self._native_context(self._canonical_key_text(context)) or ""
            location = self._canonical_key_text(location) or ""
            if isinstance(location, _lt_text_types):
                location = "".join(
                    character if 32 <= ord(character) < 127
                    else " " if ord(character) < 32 or 127 <= ord(character) <= 159
                    else character
                    for character in location).strip()
                if len(location) > 512:
                    location = location[-512:]
            if not location:
                location = "renpy-visible-" + kind
            if (not isinstance(text, _lt_text_types) or not text
                    or len(text) > 50000 or "\x00" in text
                    or not isinstance(context, _lt_text_types)
                    or len(context) > 2048 or "\x00" in context
                    or not isinstance(location, _lt_text_types)
                    or not location or len(location) > 512):
                return False
            try:
                fields = []
                for value in (text, context, location):
                    encoded = base64.b64encode(value.encode("utf-8"))
                    if not isinstance(encoded, _lt_text_types):
                        encoded = encoded.decode("ascii")
                    fields.append(encoded)
                header = ("v3\t" + self.language_session_id + "\t" + str(self.language_revision) + "\t"
                          if self.language_revision else "v1\t")
                line = (header + kind + "\t" + "\t".join(fields) + "\n").encode("ascii")
                with self.runtime_progress_lock:
                    try:
                        current_size = os.path.getsize(self.runtime_progress_path)
                    except OSError:
                        current_size = 0
                    if current_size + len(line) >= self.runtime_progress_limit:
                        with open(self.runtime_progress_path, "wb"):
                            pass
                    with open(self.runtime_progress_path, "ab") as stream:
                        stream.write(line)
                if not self.runtime_progress_confirmed:
                    self.runtime_progress_confirmed = True
                    self.outbound.put({
                        "type": "bridge_status",
                        "id": "0",
                        "kind": "status",
                        "text": "Ren'Py 剧情播放头已开始写入 runtime-progress.tsv。",
                    })
                return True
            except Exception as exception:
                if not self.runtime_progress_error_reported:
                    self.runtime_progress_error_reported = True
                    detail = self._safe_text(exception) or exception.__class__.__name__
                    self.outbound.put({
                        "type": "bridge_status",
                        "id": "0",
                        "kind": "status",
                        "text": "Ren'Py 剧情播放头文件写入失败；控制器将使用实时桥捕获继续定位。原因：" + detail[:240],
                    })
                return False

        def _record_ui_progress_once(self, widget, generation, text, context, location):
            text = self._canonical_key_text(text)
            if not isinstance(text, _lt_text_types) or not text:
                return False
            try:
                state = self.ui_generations.get(id(widget))
                if state is None or state.get("ref")() is not widget:
                    self._ui_generation(widget, False)
                    state = self.ui_generations.get(id(widget))
                # Typewriter widgets can replace their visible prefix every
                # frame while _ui_logical_source reconstructs one full value.
                # Keep one progress row until this widget's logical source
                # actually changes, even if its internal generation advances.
                if state is not None and state.get("progress_source") == text:
                    return False
                # An already resolved numeric label is one template, not a
                # new translation job for every displayed page or counter.
                if (self.local_translation and self.directory_mode
                        and re.search(r"[0-9]", text)
                        and self._cache_key("ui", text) not in self.cache):
                    numeric = self._cached_ui_numeric(text)
                    if numeric and self._cache_interpolation_compatible(text, numeric):
                        return False
                progress_written = self._record_runtime_progress(
                    "ui", text, context, location)
                # A file row locates progress but cannot carry the live context
                # observation. Report each new logical widget occurrence even
                # when file writing succeeds; the source/generation guard above
                # suppresses repeated frames, separately from lookup deduplication.
                self._report_capture(
                    "ui", text, context, None, None,
                    location or "renpy-visible-ui", "current-screen")
                if state is not None:
                    state["progress_source"] = text
                    state["progress_generation"] = generation
                return True
            except Exception:
                return False

        def _next_id(self):
            self.sequence += 1
            return str(self.sequence)

        @staticmethod
        def _clock():
            monotonic = getattr(time, "monotonic", None)
            return monotonic() if callable(monotonic) else time.time()

        @staticmethod
        def _put_optional(message, name, value):
            if isinstance(value, _lt_text_types) and value:
                message[name] = value

        def _bounded_path(self, value):
            if not isinstance(value, _lt_text_types) or len(value) <= self.metadata_path_limit:
                return value
            try:
                encoded = value.encode("utf-8")
            except Exception:
                encoded = value
            marker = "...[" + hashlib.sha256(encoded).hexdigest()[:12] + "]/"
            return marker + value[-(self.metadata_path_limit - len(marker)):]

        def _derive_path(self, branch_path, suffix):
            return self._bounded_path((branch_path or "") + suffix)

        def _lookup_message(self, message_type, request_id, entry, priority):
            message = {
                "type": message_type,
                "id": request_id,
                "kind": entry["kind"],
                "text": entry["text"],
                "priority": priority,
            }
            names = ("context",)
            if message_type == "lookup":
                names += ("speaker_key", "speaker_display", "node_id", "branch_path")
            for name in names:
                value = self._native_context(entry.get(name)) if name == "context" else entry.get(name)
                self._put_optional(message, name, value)
            return self._language_identity(message)

        def _request(self, kind, text, context=None, speaker_key=None,
                     speaker_display=None, node_id=None, branch_path=None,
                     priority="live"):
            self._report_native_language_state()
            context = self._native_context(context)
            if self._cached(kind, text, context) is not None:
                return None
            if self.directory_mode:
                self._record_runtime_miss(
                    kind, text, node_id or context or ("renpy-" + priority))
                return None
            if priority not in ("live", "background"):
                priority = "live"
            key = self._cache_key(kind, text, context)
            existing = self.inflight.get(key)
            now = self._clock()
            if existing is not None:
                request_id = existing[0]
                entry = self.request_entries.get(request_id)
                if (
                    priority == "live"
                    and entry is not None
                    and entry.get("priority") == "background"
                ):
                    entry["priority"] = "live"
                    self.outbound.put(self._lookup_message(
                        "lookup_priority", request_id, entry, "live"))
                return request_id
            request_id = self._next_id()
            self.inflight[key] = (request_id, now)
            self.request_keys[request_id] = key
            entry = {
                "kind": kind, "text": text, "context": context,
                "speaker_key": speaker_key, "speaker_display": speaker_display,
                "node_id": node_id, "branch_path": branch_path,
                "priority": priority,
            }
            self.request_entries[request_id] = entry
            self.outbound.put(self._lookup_message(
                "lookup", request_id, entry, priority))
            return request_id

        def _report_translation_applied(self, request_id, kind, text, context,
                                        status, applied, total, failed, reason=None,
                                        retryable=False):
            message = {
                "type": "translation_applied",
                "id": request_id,
                "kind": kind,
                "text": text,
                "context": self._native_context(context) or "",
                "status": status,
                "applied": applied,
                "total": total,
                "failed": failed,
                "retryable": _lt_builtins.bool(retryable),
            }
            self._put_optional(message, "reason", reason)
            self.outbound.put(self._language_identity(message))

        def _finish_request(self, request_id, kind, text, context=None):
            key = self.request_keys.pop(request_id, None)
            if key != self._cache_key(kind, text, context):
                if key is not None:
                    self.request_keys[request_id] = key
                return False
            existing = self.inflight.get(key)
            if existing is not None and existing[0] == request_id:
                self.inflight.pop(key, None)
            return True

        def _finish_background_request(self, request_id):
            if request_id not in self.background_pending_ids:
                return
            self.background_pending_ids.discard(request_id)
            if len(self.background_pending_ids) <= self.background_refill_low_watermark:
                self._queue_next_background_batch()

        def _requeue_background_entry(self, entry):
            if not isinstance(entry, _lt_python_dict):
                return
            try:
                key = self._cache_key(
                    entry["kind"], entry["text"], entry.get("context"))
            except Exception:
                return
            if key in self.background_retry_keys:
                return
            self.background_retry_keys.add(key)
            retry_entry = _lt_python_dict(entry)
            retry_entry["retry_not_before"] = self._clock() + self.failed_retry_delay
            self.background_entries.append(retry_entry)

        def _mark_request_failed(self, request_id, kind, source, context,
                                 request_entry, was_background):
            retry_not_before = self._clock() + self.failed_retry_delay
            if kind == "dialogue":
                current = self.current_dialogue
                if (
                    current is not None
                    and current.get("source") == source
                    and current.get("context") == context
                ):
                    current.update(
                        requested=False, id=None,
                        retry_not_before=retry_not_before)
            else:
                waiting = self.menu_waiting.get(
                    self._cache_key("menu", source, context))
                if waiting is not None:
                    waiting.update(
                        requested=False, id=None,
                        retry_not_before=retry_not_before)
                for binding in self.ui_bindings.values():
                    if (binding.get("kind") == "menu" and binding.get("source") == source
                            and binding.get("context") == context):
                        binding.update(requested=False, retry_not_before=retry_not_before)
            if was_background:
                self._requeue_background_entry(request_entry)
            self._finish_background_request(request_id)

        def start(self):
            if not self.enabled:
                return
            self._register_live_font_bridge()
            self._configure_native_chinese()
            self._select_auto_base()
            self._install_hooks()
            callbacks = getattr(renpy.config, "periodic_callbacks", None)
            if callbacks is None or not hasattr(callbacks, "append"):
                self.enabled = False
                return
            if self.pump not in callbacks:
                callbacks.append(self.pump)
            self.outbound.put({
                "type": "bridge_status",
                "id": "0",
                "kind": "status",
                "text": "Ren'Py 桥已启动。",
            })
            self.thread = threading.Thread(
                target=self._network_loop,
                name="TranslatorLabRenPyBridge",
            )
            self.thread.daemon = True
            self.thread.start()

        def _report_capture(self, kind, text, context=None, speaker_key=None,
                            speaker_display=None, node_id=None, branch_path=None, route_anchor=False):
            self._report_native_language_state()
            self._report_playback_state()
            context = self._native_context(context)
            message = {
                "type": "capture",
                "id": self._next_id(),
                "kind": kind,
                "text": text,
            }
            self._put_optional(message, "context", context)
            self._put_optional(message, "speaker_key", speaker_key)
            self._put_optional(message, "speaker_display", speaker_display)
            self._put_optional(message, "node_id", node_id)
            self._put_optional(message, "branch_path", branch_path)
            if route_anchor:
                message["route_anchor"] = True
            self.outbound.put(self._language_identity(message))
            return message["id"]

        def _waiting_during_skip(self):
            # The skip-after-choices preference can keep skipping true for
            # the entire choice interaction, including a held Ctrl key.
            if getattr(self, "menu_depth", 0) and getattr(self, "menu_sources", None):
                return True
            if getattr(self, "called_choice_screen", None) is not None:
                for binding in self.ui_bindings.values():
                    if binding.get("called_screen") is not None and self._screen_menu_binding_active(binding):
                        return True
            current = getattr(self, "current_dialogue", None)
            if not current or current.get("binding_stale") or self._clock() - current.get("stable_since", self._clock()) < 0.5:
                return False
            widget = self._resolve_widget(current)
            return (widget is not None and current.get("expected_display") is not None
                    and self._dialogue_current_text(widget) == current.get("expected_display"))

        def _report_playback_state(self, force=False):
            self._report_native_language_state()
            # Read only the game engine's own skipping state, never OS keyboard state.
            try:
                read = getattr(renpy, "is_skipping", None)
                if callable(read):
                    skipping = _lt_builtins.bool(read())
                elif hasattr(getattr(renpy, "config", None), "skipping"):
                    skipping = _lt_builtins.bool(renpy.config.skipping)
                else:
                    return False
                waiting = skipping and self._waiting_during_skip()
                choice = waiting and _lt_builtins.bool(getattr(self, "menu_depth", 0)
                        or getattr(self, "called_choice_screen", None) is not None)
                was_skipping = getattr(self, "_reported_skipping", None)
                was_waiting = getattr(self, "_reported_waiting", False)
                if not force and skipping == was_skipping and waiting == was_waiting and choice == getattr(self, "_reported_choice", False):
                    return False
                self._reported_choice = choice
                self._reported_skipping = skipping
                self._reported_waiting = waiting
                if skipping:
                    self._route_continuation = None
                    self._route_continuation_reply = None
                message = {"type": "playback_state", "version": 1, "skipping": skipping}
                if waiting:
                    message["waiting_input"] = True
                if choice:
                    message["waiting_choice"] = True
                self.outbound.put(self._language_identity(message))
                if was_skipping and (not skipping or waiting and not was_waiting):
                    # Replay visible misses on the next pump, even without
                    # a new render, rollback or change of focus.
                    current = getattr(self, "current_dialogue", None)
                    if current is not None:
                        current["next_capture_at"] = 0.0
                    for item in getattr(self, "menu_waiting", {}).values():
                        item["next_capture_at"] = 0.0
                    for binding in getattr(self, "ui_bindings", {}).values():
                        if binding.get("kind") == "menu":
                            binding["next_capture_at"] = 0.0
                return True
            except Exception:
                return False

        def _network_loop(self):
            while self.enabled:
                connection = None
                try:
                    connection = socket.create_connection(("127.0.0.1", self.port), 2.0)
                    connection.settimeout(2.0)
                    hello = json.dumps({
                        "type": "bridge_hello",
                        "pid": os.getpid(),
                    }, ensure_ascii=False)
                    if not isinstance(hello, bytes): hello = hello.encode("utf-8")
                    connection.sendall(hello + b"\n")
                    incoming = b""
                    while self.enabled:
                        while True:
                            try:
                                message = self.outbound.get_nowait()
                            except queue.Empty:
                                break
                            payload = json.dumps(message, ensure_ascii=False)
                            if not isinstance(payload, bytes):
                                payload = payload.encode("utf-8")
                            connection.sendall(payload + b"\n")

                        # Poll reads quickly without giving outbound writes
                        # the same 10 ms deadline during a burst of captures.
                        readable, _, _ = select.select([connection], [], [],
                                                       0.01 if self.local_translation else 0.08)
                        if not readable:
                            continue
                        chunk = connection.recv(16384)
                        if not chunk:
                            raise IOError("connection closed")
                        incoming += chunk
                        while b"\n" in incoming:
                            line, incoming = incoming.split(b"\n", 1)
                            if not line:
                                continue
                            message = self._decode_message(line)
                            if message is not None:
                                self.inbound.put(message)
                except Exception:
                    time.sleep(0.25)
                finally:
                    if connection is not None:
                        try:
                            connection.close()
                        except Exception:
                            pass

        @staticmethod
        def _decode_message(line):
            try:
                message = json.loads(line.decode("utf-8"))
                if isinstance(message, _lt_python_dict):
                    return message
            except Exception:
                pass
            return None

        @staticmethod
        def _already_chinese(text):
            if not isinstance(text, _lt_text_types):
                return False
            plain = re.sub(r"\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]|<[^>\r\n]*>", "", text)
            if re.search(u"[\u3040-\u30ff\uac00-\ud7af]", plain):
                return False
            han = len(re.findall(u"[\u3400-\u9fff]", plain))
            other = sum(1 for char in plain if char.isalpha() and not u"\u3400" <= char <= u"\u9fff")
            return han > 0 and (other == 0 or han >= 4 and other <= max(6, han))

        @staticmethod
        def _game_owned_language_file(filename):
            if not isinstance(filename, _lt_text_types) or not filename:
                return False
            parts = filename.replace("\\", "/").lower().split("/")
            return ("common" not in parts and not any(
                part == "live_translator" or part.startswith(("live_translator_", "zz_live_translator_"))
                for part in parts))

        @staticmethod
        def _fallback_interpolation_signature(text, tags=None):
            # Data-only compatibility parser for engines without substitutions.parse.
            # Keep entire expressions, conversions and formats, including duplicate
            # occurrences. Never resolve names or evaluate future game state.
            fields, index, size = [], 0, len(text)
            flags = "rstiqulc!"
            tag = None
            while index < size:
                if text[index] != "[":
                    if tags is not None:
                        if tag is not None:
                            if text[index] == "}":
                                if index == tag + 1:
                                    return None
                                tags.append(text[tag:index + 1])
                                tag = None
                        elif text[index] == "{":
                            if text[index:index + 2] == "{{":
                                index += 2
                                continue
                            tag = index
                    index += 1
                    continue
                if text[index:index + 2] == "[[":
                    index += 2
                    continue
                start = index + 1
                index = start
                brackets = parens = 0
                separator = None
                while index < size:
                    char = text[index]
                    if char in ("'", '"'):
                        quote = char * (3 if text[index:index + 3] == char * 3 else 1)
                        index += len(quote)
                        while index < size and text[index:index + len(quote)] != quote:
                            index += 2 if text[index] == "\\" else 1
                        if index >= size:
                            return None
                        index += len(quote)
                        continue
                    if char == "(":
                        parens += 1
                    elif char == ")":
                        if not parens:
                            return None
                        parens -= 1
                    elif not parens:
                        if char == "[":
                            brackets += 1
                        elif char == "]":
                            if not brackets:
                                break
                            brackets -= 1
                        elif not brackets and (char == ":" or char == "!" and text[index:index + 2] != "!="):
                            separator = index
                            break
                    index += 1
                if index >= size or parens or brackets:
                    return None
                expression = text[start:index]
                conversion = formatting = None
                if separator is not None:
                    delimiter = text[index]
                    tail_start = index + 1
                    end = text.find("]", tail_start)
                    if end < 0:
                        return None
                    tail = text[tail_start:end]
                    if delimiter == "!":
                        conversion, colon, formatting = tail.partition(":")
                        if not colon:
                            formatting = None
                    else:
                        formatting = tail
                        # Ren'Py also accepts a conversion after the format.
                        if "!" in tail:
                            before, unused, after = tail.partition("!")
                            if after and all(char in flags for char in after):
                                formatting, conversion = before, after
                    index = end
                if not expression.strip() or expression.strip() == "=":
                    return None
                if conversion is not None and (not conversion or any(char not in flags for char in conversion)):
                    return None
                fields.append((expression, conversion or "", formatting or ""))
                index += 1
            if tag is not None:
                return None
            return sorted(fields)

        def _native_interpolation_signature(self, text):
            if not isinstance(text, _lt_text_types) or "\x00" in text:
                return None
            try:
                parser = getattr(getattr(globals().get("renpy"), "substitutions", None), "parse", None)
                if not callable(parser):
                    return self._fallback_interpolation_signature(text)
                fields = []
                # The engine parser reads syntax only; interpolate/substitute and
                # game expression evaluators are deliberately never called here.
                for unused_literal, expression, conversion, formatting in parser(text):
                    if expression is None:
                        continue
                    if (not expression.strip() or expression.strip() == "="
                            or conversion is not None and not conversion):
                        return None
                    fields.append((expression, conversion or "", formatting or ""))
                return sorted(fields)
            except Exception:
                return None

        def _native_say_block(self, node, identifier, language):
            if node is None or not self._game_owned_language_file(getattr(node, "filename", None)):
                return None
            if (getattr(node, "identifier", identifier) != identifier
                    or getattr(node, "language", language) != language):
                return None
            kind = node.__class__.__name__
            if kind == "TranslateSay":
                return [node]
            if kind != "Translate":
                return None
            block = getattr(node, "block", None)
            if not isinstance(block, (_lt_python_list, _lt_python_tuple)) or not block:
                return None
            if any(child.__class__.__name__ != "Say" for child in block):
                return None
            return block

        def _guard_native_interpolation(self, translator, target, source):
            # Audit exact loaded TL pairs before Ren'Py activates the bundled
            # language. Character substitution occurs before our rendering hooks.
            # Recover only source text in memory; never guess renamed variables,
            # rewrite game statements, change links or write files/player state.
            result = {"repaired": 0, "unpaired": 0, "malformed_unresolved": 0}
            languages = getattr(translator, "language_translates", {})
            defaults = getattr(translator, "default_translates", {})
            for (identifier, language), node in languages.items():
                if language != target or not self._game_owned_language_file(getattr(node, "filename", None)):
                    continue
                block = self._native_say_block(node, identifier, target)
                source_node = (languages.get((identifier, source)) if source
                               else defaults.get(identifier))
                source_block = self._native_say_block(source_node, identifier, source or None)
                paired = (block is not None and source_block is not None
                          and len(block) == len(source_block)
                          and all(getattr(child, "who", None) == getattr(original, "who", None)
                                  for child, original in zip(block, source_block)))
                # A non-Say block is never edited. Still inspect its direct Say
                # text so a known malformed target cannot be automatically adopted.
                inspect = ([node] if node.__class__.__name__ == "TranslateSay"
                           else getattr(node, "block", ()))
                for index, child in enumerate(inspect):
                    if child.__class__.__name__ not in ("Say", "TranslateSay"):
                        continue
                    translated = getattr(child, "what", None)
                    # A deliberate empty caption has no expression to execute.
                    # Whole empty template files retain their separate >=8 rule.
                    if isinstance(translated, _lt_text_types) and not translated.strip():
                        continue
                    target_signature = self._native_interpolation_signature(translated)
                    original = getattr(source_block[index], "what", None) if paired else None
                    source_signature = self._native_interpolation_signature(original)
                    if source_signature is None:
                        result["unpaired"] += 1
                        if target_signature is None:
                            result["malformed_unresolved"] += 1
                        continue
                    if target_signature != source_signature:
                        child.what = original
                        result["repaired"] += 1
            strings = getattr(translator, "strings", {})
            table = strings.get(target)
            translations = getattr(table, "translations", {})
            locations = getattr(table, "translation_loc", {})
            source_strings = getattr(strings.get(source), "translations", {}) if source else None
            for key, translated in translations.items():
                location = locations.get(key)
                if not location or not self._game_owned_language_file(location[0]):
                    continue
                if isinstance(translated, _lt_text_types) and not translated.strip():
                    continue
                original = source_strings.get(key) if source else key
                source_signature = self._native_interpolation_signature(original)
                target_signature = self._native_interpolation_signature(translated)
                if source_signature is None:
                    result["unpaired"] += 1
                    if target_signature is None:
                        result["malformed_unresolved"] += 1
                    continue
                if target_signature != source_signature:
                    translations[key] = original
                    result["repaired"] += 1
            self.native_interpolation_audit = result
            return result

        def _select_auto_base(self):
            # Ren'Py uses a saved preference when RENPY_LANGUAGE is absent.
            # Select the authored base once at start, never on interact/load.
            if (getattr(self, "auto_source", "") not in ("en", "ja")
                    or getattr(self, "source_renpy_language", "") or getattr(self, "native_language", "")):
                return
            callbacks = getattr(renpy.config, "start_callbacks", None)
            if callbacks is None or not hasattr(callbacks, "append"):
                return
            def select_base():
                try:
                    if select_base in callbacks:
                        callbacks.remove(select_base)
                    if self._native_source_layer() and not getattr(self, "native_language", ""):
                        renpy.change_language(None)
                except Exception:
                    return
            callbacks.append(select_base)

        def _configure_native_chinese(self):
            if not self.target_language.lower().startswith("zh"):
                return
            # Engine TL dictionaries cover source and compiled/archive-only packs.
            # Only inspect data already loaded by the game, never run TL callbacks.
            traditional = self.target_language.lower().replace("_", "-") in ("zh-tw", "zh-hk", "zh-hant")
            aliases = (("tchinese", "zhtw", "chinese_traditional", "traditional_chinese", "traditionalchinese", "zh_tw", "zh_hant", "cht", "tradch") if traditional else
                       ("schinese", "zhcn", "chinese_simplified", "simplified_chinese", "simplifiedchinese", "zh_cn", "zh_hans", "chs", "simpch", "chinese", "zh", "cn", "chinae", "chinacl"))
            try:
                translator = renpy.game.script.translator
                available = _lt_python_set(getattr(translator, "strings", {}).keys())
                available.update(key[1] for key in getattr(translator, "language_translates", {}))
                planned = getattr(self, "planned_target", None)
                if planned is not None and planned.lower() in ("zh", "cn", "chinese"):
                    aliases = aliases + (planned.lower(),)
                names = sorted(name for name in available if isinstance(name, _lt_text_types)
                               and name.lower() in aliases and (planned is None or name == planned))
                if not names:
                    return
                scores = _lt_python_dict((name, 0) for name in names)
                for (identifier, language), node in getattr(translator, "language_translates", {}).items():
                    if language not in scores or not self._game_owned_language_file(getattr(node, "filename", None)):
                        continue
                    block = [node] if node.__class__.__name__ == "TranslateSay" else getattr(node, "block", ())
                    if any(self._already_chinese(getattr(child, "what", None)) for child in block):
                        scores[language] += 1
                for language, table in getattr(translator, "strings", {}).items():
                    if language not in scores:
                        continue
                    locations = getattr(table, "translation_loc", {})
                    for original, translated in getattr(table, "translations", {}).items():
                        location = locations.get(original)
                        if location and self._game_owned_language_file(location[0]) and self._already_chinese(translated):
                            scores[language] += 1
                selected = max(names, key=lambda name: (scores[name], -aliases.index(name.lower())))
                if not scores[selected]:
                    return
                source = self.source_renpy_language
                if not source and self.source_language.lower().startswith("en"):
                    source = next((name for name in ("english", "en") if name in available), "")
                audit = self._guard_native_interpolation(translator, selected, source)
                if audit["repaired"]:
                    self.outbound.put({"type": "bridge_status", "id": "0", "kind": "status",
                        "text": "自带中文插值与精确原文不一致，已在内存中恢复 " + str(audit["repaired"]) + " 条原文，交由现有翻译流程处理。"})
                if audit["unpaired"]:
                    self.outbound.put({"type": "bridge_status", "id": "0", "kind": "status",
                        "text": "自带中文有 " + str(audit["unpaired"]) + " 条文本缺少可信原文配对，未猜测或改写插值。"})
                if audit["malformed_unresolved"]:
                    self.outbound.put({"type": "bridge_status", "id": "0", "kind": "status",
                        "text": "自带中文有无法安全恢复的插值语法，已跳过自动启用该语言，沿用翻译器语言层。"})
                    return
                self.native_language = selected
                self.source_renpy_language = source
                self.bundled_native_language = selected
                native_controls = getattr(getattr(renpy, "store", None), "_lt_native_languages", None)
                font_languages = getattr(native_controls, "font_languages", None)
                if font_languages is not None:
                    # Native Chinese text bypasses live replacement, so its own
                    # menus also need the common glyph resolver. Keep ownership
                    # and the game's native language identity unchanged.
                    font_languages.add(selected)
                asset_languages = getattr(native_controls, "asset_languages", None)
                if asset_languages is not None:
                    asset_languages[selected] = source or "english"
                repaired = self._fill_empty_native_templates(translator, selected, source)
                # Ren'Py's normal start label reads this after init. Do not call
                # change_language during init or change a running player's choice.
                os.environ["RENPY_LANGUAGE"] = selected
                self.outbound.put({"type": "bridge_status", "id": "0", "kind": "status",
                    "text": "已使用游戏自带中文（" + selected + "）；仅补译缺失内容。"})
                if repaired:
                    self.outbound.put({"type": "bridge_status", "id": "0", "kind": "status",
                        "text": "自带中文存在整份空模板，已借用原生源语言恢复 " + str(repaired) + " 条待译文本。"})
            except Exception:
                return

        def _fill_empty_native_templates(self, translator, target, source):
            # Some bundled TL packs contain hundreds of new "" / say "" stubs.
            # A single empty entry may intentionally hide a label: only whole
            # game-owned files with >= 8 text stubs and no nonempty text qualify.
            # Modify text fields in memory, never TL files, statements or links.
            if not source or source == target:
                return 0
            strings = getattr(translator, "strings", {})
            table = strings.get(target)
            source_strings = getattr(strings.get(source), "translations", {})
            translations = getattr(table, "translations", {})
            locations = getattr(table, "translation_loc", {})
            groups, blocked, edits = {}, _lt_python_set(), []
            def record(filename, text):
                if not self._game_owned_language_file(filename) or not isinstance(text, _lt_text_types):
                    return None
                key = filename.replace("\\", "/")
                groups.setdefault(key, []).append(text)
                return key
            for original, text in translations.items():
                location = locations.get(original)
                if not location:
                    continue
                key = record(location[0], text)
                replacement = source_strings.get(original)
                if key and isinstance(replacement, _lt_text_types) and replacement.strip():
                    edits.append((key, translations, original, replacement, False))
            languages = getattr(translator, "language_translates", {})
            for (identifier, language), node in languages.items():
                if language != target:
                    continue
                filename = getattr(node, "filename", "")
                source_node = languages.get((identifier, source))
                block = [node] if node.__class__.__name__ == "TranslateSay" else getattr(node, "block", ())
                source_block = ([source_node] if source_node is not None and source_node.__class__.__name__ == "TranslateSay"
                                else getattr(source_node, "block", ()))
                for index, child in enumerate(block):
                    if child.__class__.__name__ not in ("Say", "TranslateSay"):
                        blocked.add(filename.replace("\\", "/"))
                        continue
                    key = record(filename, getattr(child, "what", None))
                    if len(block) != len(source_block):
                        continue
                    original = source_block[index]
                    replacement = getattr(original, "what", None)
                    if (key and original.__class__.__name__ in ("Say", "TranslateSay")
                            and getattr(child, "who", None) == getattr(original, "who", None)
                            and isinstance(replacement, _lt_text_types) and replacement.strip()):
                        edits.append((key, child, "what", replacement, True))
            empty_files = _lt_python_set(key for key, values in groups.items()
                if key not in blocked and len(values) >= 8 and not any(value.strip() for value in values))
            count = 0
            for key, owner, field, replacement, attribute in edits:
                if key not in empty_files:
                    continue
                if attribute:
                    setattr(owner, field, replacement)
                else:
                    owner[field] = replacement
                count += 1
            return count

        def _native_target_layer_active(self):
            # The native target TL may supply already translated strings. This
            # is separate from whether the translator session can keep working.
            expected = getattr(self, "native_language", "")
            preferences = getattr(getattr(globals().get("renpy"), "game", None), "preferences", None)
            return (_lt_bool(expected) and preferences is not None
                    and getattr(preferences, "language", None) == expected)

        def _retire_language_bindings(self):
            # A Language action rebuilds native text, sometimes reusing widgets.
            # Retire source owners before any new capture or late application.
            self.current_dialogue = None
            self._clear_menu_context()
            self.ui_bindings.clear()
            self.ui_skipped_generations.clear()
            for state in self.ui_generations.values():
                state["generation"] += 1
                state.pop("progress_source", None)
                state.pop("progress_generation", None)
            self.inflight.clear()
            self.request_keys.clear()
            self.request_entries.clear()
            self.background_pending_ids.clear()
            self.background_retry_keys.clear()
            self.background_entries = []
            self.background_priority_entries = []
            self.background_cursor = 0
            self.background_priority_cursor = 0
            if not self.directory_mode:
                self.background_started = False
            self._route_continuation = None
            self._route_continuation_reply = None
            self._last_route_prediction_capture = None
            self.script_nodes = None
            self.script_index_by_identity = None
            self.inactive_translation_nodes.clear()
            self._reported_skipping = None

        def _native_language_active(self):
            # Native language choices are source/display-layer changes. They do
            # not disable the target requested by the translator's settings.
            if not getattr(self, "enabled", True):
                return False
            self._report_native_language_state()
            return True

        def _language_identity(self, message):
            if getattr(self, "language_revision", 0):
                message["language_session_id"] = self.language_session_id
                message["language_revision"] = self.language_revision
            return message

        def _language_message_current(self, message):
            session = message.get("language_session_id")
            revision = message.get("language_revision")
            if session is None and revision is None:
                return True  # Legacy controllers retain exact request checks.
            return (session == self.language_session_id
                    and isinstance(revision, _lt_integer_types)
                    and not isinstance(revision, _lt_bool)
                    and revision == self.language_revision)

        def _report_native_language_state(self, force=False):
            if not hasattr(self, "language_session_id"):
                return
            preferences = getattr(getattr(globals().get("renpy"), "game", None), "preferences", None)
            if preferences is None:
                return
            current = getattr(preferences, "language", None) or ""
            if not isinstance(current, _lt_text_types):
                return
            observed = self._native_language_observed
            changed = not observed or current != self._observed_native_language
            if changed:
                self.language_revision += 1
                self._observed_native_language = current
                self._native_language_observed = True
                if observed:
                    if current not in (getattr(self, "source_renpy_language", ""),
                                       getattr(self, "bundled_native_language", "")):
                        self._auto_language_switched = True
                    self._retire_language_bindings()
                self.cache_by_text = self._build_cache_by_text(self.cache)
            expected = getattr(self, "native_language", "") or self.target_language
            state = (current, expected, self.language_revision)
            if not force and state == getattr(self, "_reported_native_language", None):
                return
            self._reported_native_language = state
            self.outbound.put(self._language_identity({
                "type": "native_language_state", "version": 2,
                "active": True, "language": current,
                "expected_language": expected}))

        @staticmethod
        def _loaded_nodes(script):
            nodes = getattr(script, "all_stmts", None)
            if nodes:
                return iter(nodes)
            mapping = getattr(script, "namemap", None)
            if not mapping:
                mapping = getattr(getattr(script, "translator", None), "default_translates", {})
            values = getattr(mapping, "itervalues", None)
            return values() if values is not None else iter(mapping.values())

        def _loaded_dialogue_rows(self, script):
            # Walk only parsed literals. Never call lookup, execute, predict or evaluate
            # an expression. Exclude translated Say children even if also in all_stmts.
            excluded = _lt_python_set()
            for node in self._loaded_nodes(script):
                yield None
                if (node.__class__.__name__ == "Translate"
                        and getattr(node, "language", None) is not None):
                    for child in getattr(node, "block", ()) or ():
                        excluded.add(id(child))
                        yield None
            for node in self._loaded_nodes(script):
                yield None
                if getattr(node, "language", None) is not None:
                    continue
                children = (getattr(node, "block", ()) or ()
                            if node.__class__.__name__ == "Translate" else (node,))
                for child in children:
                    yield None
                    kind = child.__class__.__name__
                    if (kind not in ("Say", "TranslateSay", "Menu") or id(child) in excluded
                            or getattr(child, "language", None) is not None):
                        continue
                    filename = getattr(child, "filename", None)
                    if (not self._game_owned_language_file(filename)
                            or "tl" in filename.replace("\\", "/").lower().split("/")):
                        continue
                    if kind == "Menu":
                        for item in getattr(child, "items", ()) or ():
                            yield item[0] if isinstance(item, (tuple, _lt_python_list)) and item else None
                    else:
                        yield getattr(child, "what", None)

        def _write_loaded_dialogue(self, destination):
            path = base64.b64decode(destination).decode("utf-8")
            if (not os.path.isabs(path) or os.path.basename(os.path.dirname(path)) != "Dialogue"
                    or not re.match(r"^[0-9]{8}-[0-9]{6}-[0-9a-f]{32}\.tab\Z", os.path.basename(path))):
                raise ValueError("Unexpected capture destination")
            partial = path + ".part"
            flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
            handle = os.open(partial, flags, 384)
            try:
                seen = _lt_python_set()
                with os.fdopen(handle, "wb") as output:
                    output.write(b"Identifier\tCharacter\tDialogue\tFilename\tLine Number\n")
                    for text in self._loaded_dialogue_rows(renpy.game.script):
                        yield None
                        if (not isinstance(text, _lt_text_types) or len(text) > 8192
                                or not text.strip() or text in seen
                                or re.search(r"[\x00-\x08\x0b-\x1f\x7f-\x9f]", text)):
                            continue
                        if len(seen) >= 250000:
                            raise ValueError("Too many rows")
                        seen.add(text)
                        value = text.replace("\\", "\\\\").replace("\t", "\\t").replace("\n", "\\n")
                        line = ("\t\t" + value + "\tloaded.rpy\t" + str(len(seen)) + "\n").encode("utf-8")
                        if output.tell() + len(line) > 67108864:
                            raise ValueError("Table too large")
                        output.write(line)
                if not seen or os.path.exists(path):
                    raise ValueError("No rows or target already exists")
                os.rename(partial, path)
                self._dialogue_status("Ren’Py dialogue.tab · " + str(len(seen)))
            finally:
                try:
                    os.remove(partial)
                except OSError:
                    pass

        def _dialogue_status(self, text):
            self.outbound.put({"type": "bridge_status", "id": "0", "kind": "status", "text": text})

        def _capture_dialogue_slice(self):
            try:
                if self._dialogue_destination:
                    destination = self._dialogue_destination
                    self._dialogue_destination = ""
                    self._dialogue_job = self._write_loaded_dialogue(destination)
                deadline = self._clock() + 0.002
                for index in range(1024):
                    next(self._dialogue_job)
                    if index % 16 == 0 and self._clock() >= deadline:
                        break
            except StopIteration:
                self._dialogue_job = None
            except Exception:
                self._dialogue_job = None
                self._dialogue_status("Ren’Py dialogue.tab · export unavailable")

        def pump(self):
            if not self.enabled:
                return
            self._report_native_language_state()
            self._report_playback_state()
            self._install_hooks()
            if self._reload_cache_if_changed():
                self._apply_ui_cache_reload()
            for unused in range(100):
                try:
                    message = self.inbound.get_nowait()
                except queue.Empty:
                    break
                self._apply_message(message)
            self._submit_stable_text()
            self._heartbeat_visible_untranslated()
            if getattr(self, "_dialogue_destination", "") or getattr(self, "_dialogue_job", None) is not None:
                self._capture_dialogue_slice()

        def _apply_message(self, message):
            if not getattr(self, "enabled", True):
                return
            self._report_native_language_state()
            message_type = message.get("type")
            if (message_type != "bridge_reset"
                    and not self._language_message_current(message)):
                return
            if message_type == "bridge_reset":
                self._report_native_language_state(force=True)
                self._report_playback_state(force=True)
                first_connection = not self.background_started
                self._reset_requests_for_reconnect()
                if first_connection:
                    if self.directory_mode:
                        self.background_started = True
                        self.outbound.put({
                            "type": "bridge_status",
                            "id": "0",
                            "kind": "status",
                            "text": "Ren'Py 已启用增量目录译库；未译原文可继续游玩，新译文发布后会安全热载。",
                        })
                    else:
                        self._start_static_script_scan()
                return
            if message_type == "prediction_continue":
                self._continue_route_prediction(message)
                return
            if message_type not in ("translation", "translation_failed"):
                return
            request_id = message.get("id")
            kind = message.get("kind")
            source = message.get("text")
            context = message.get("context")
            if context == "":
                context = None
            if (
                not isinstance(request_id, _lt_text_types)
                or kind not in ("dialogue", "menu")
                or not isinstance(source, _lt_text_types)
                or (context is not None and not isinstance(context, _lt_text_types))
            ):
                return
            context = self._native_context(context)

            request_entry = self.request_entries.get(request_id)
            was_background = request_id in self.background_pending_ids
            matched = self._finish_request(request_id, kind, source, context)
            if not matched and request_id != "cache":
                self._report_translation_applied(
                    request_id, kind, source, context,
                    "failed", 0, 1, 1, "mismatch")
                return
            if matched:
                self.request_entries.pop(request_id, None)
            if message_type == "translation_failed":
                self._mark_request_failed(
                    request_id, kind, source, context,
                    request_entry, was_background)
                return

            translation = message.get("translation")
            if not self._cache_interpolation_compatible(source, translation):
                self._mark_request_failed(
                    request_id, kind, source, context,
                    request_entry, was_background)
                self._report_translation_applied(
                    request_id, kind, source, context,
                    "failed", 0, 1, 1, "invalid_translation")
                return
            self._store_cached(kind, source, translation, context)
            if not self._native_language_active():
                return
            priority = (
                request_entry.get("priority")
                if isinstance(request_entry, _lt_python_dict)
                else None
            )
            if kind == "dialogue":
                current = self.current_dialogue
                if (
                    current is not None
                    and current.get("source") == source
                    and current.get("context") == context
                ):
                    applied, reason = self._apply_dialogue(current, translation)
                    if applied:
                        current["translation_applied"] = True
                        current.pop("pending_apply_ack", None)
                    elif reason == "stale":
                        current.pop("pending_apply_ack", None)
                    else:
                        current["pending_apply_ack"] = {
                            "id": request_id, "kind": kind, "text": source,
                            "context": context,
                        }
                    if reason == "stale":
                        self._report_translation_applied(
                            request_id, kind, source, context,
                            "unbound", 0, 0, 0, reason, False)
                    else:
                        self._report_translation_applied(
                            request_id, kind, source, context,
                            "applied" if applied else "failed",
                            1 if applied else 0, 1, 0 if applied else 1, reason,
                            not applied)
                else:
                    self._report_translation_applied(
                        request_id, kind, source, context,
                        "unbound", 0, 0 if priority == "background" else 1, 0,
                        "cache" if priority == "background" else "mismatch")
                self._finish_background_request(request_id)
                return

            key = self._cache_key("menu", source, context)
            waiting = self.menu_waiting.pop(key, None)
            self._finish_background_request(request_id)
            if waiting is None:
                # Screen menus retain their original caption/action objects.
                # Only Text widgets that still belong to this menu may change.
                screen_applied = 0
                for binding in list(self.ui_bindings.values()):
                    if (binding.get("kind") == "menu"
                            and binding.get("source") == source
                            and binding.get("context") == context
                            and self._apply_ui_binding(binding, translation, False)):
                        screen_applied += 1
                self._report_translation_applied(
                    request_id, kind, source, context,
                    "applied" if screen_applied else "unbound", screen_applied,
                    screen_applied or (0 if priority == "background" else 1), 0,
                    "applied" if screen_applied else
                    ("cache" if priority == "background" else "mismatch"))
                return
            total = len(waiting.get("entries", {}))
            applied = 0
            failed = 0
            for binding in list(waiting.get("entries", {}).values()):
                try:
                    if len(binding) == 5:
                        items, position, entry, action, visible_caption = binding
                    elif len(binding) == 4:
                        items, position, entry, action = binding
                        visible_caption = self._visible_menu_caption(entry)
                    else:
                        entry, action = binding
                        items, position = None, None
                        visible_caption = self._visible_menu_caption(entry)
                    if (
                        not isinstance(items, _lt_python_list)
                        or position < 0 or position >= len(items)
                        or items[position] is not entry
                    ):
                        continue
                    found_action, current_action = self._menu_entry_action(entry)
                    if (not found_action or current_action is not action
                            or self._visible_menu_caption(entry) != visible_caption):
                        continue
                    unused_entry, changed = self._replace_menu_caption(
                        items, position, entry, source, translation)
                    if changed:
                        applied += 1
                except Exception:
                    failed += 1
            refresh_failure = None
            if applied:
                try:
                    restart = getattr(renpy, "restart_interaction", None)
                    if callable(restart):
                        restart()
                    else:
                        refresh_failure = "widget_missing"
                except Exception:
                    refresh_failure = "set_text_failed"
            if refresh_failure is not None:
                failed += applied
                applied = 0
                status, reason = "failed", refresh_failure
            elif applied:
                status = "applied"
                reason = "cache" if request_id == "cache" else "applied"
            elif failed:
                status, reason = "failed", "set_text_failed"
            else:
                status, reason = "unbound", "mismatch"
            self._report_translation_applied(
                request_id, kind, source, context,
                status, applied, total, failed, reason)

        def _reset_requests_for_reconnect(self):
            self._route_continuation = None
            self._route_continuation_reply = None
            self._last_route_prediction_capture = None
            self.inflight.clear(); self.request_keys.clear(); self.request_entries.clear()
            self.background_pending_ids.clear()
            self.background_retry_keys.clear()
            current = self.current_dialogue
            if current is not None:
                current.update(requested=False, id=None, retry_not_before=0.0)
            for waiting in self.menu_waiting.values():
                waiting.update(requested=False, id=None, retry_not_before=0.0)
            for binding in self.ui_bindings.values():
                if binding.get("kind") == "menu":
                    binding.update(requested=False, retry_not_before=0.0)
            if self.background_started:
                self.background_cursor = 0
                self.background_priority_entries = []
                self.background_priority_cursor = 0
                self._queue_next_background_batch()

        @staticmethod
        def _is_ast_node(value):
            if (
                value is None
                or isinstance(value, _lt_text_types)
                or isinstance(value, (tuple, _lt_python_list, _lt_python_dict))
            ):
                return False
            try:
                node_type = getattr(getattr(renpy, "ast", None), "Node", None)
                if isinstance(node_type, _lt_builtins.type) and isinstance(value, node_type):
                    return True
            except Exception:
                pass
            try:
                value_type = value.__class__
                return (
                    value_type.__module__.startswith("renpy.ast")
                    and callable(getattr(value, "execute", None))
                )
            except Exception:
                return False

        @staticmethod
        def _current_ast_node():
            try:
                context = renpy.game.context()
                current = getattr(context, "current", None)
                if _TranslatorLabBridge._is_ast_node(current):
                    return current
                return renpy.game.script.lookup(current)
            except Exception:
                return None

        def _effective_translation_node(self, node):
            """Resolve Ren'Py's language dispatch without executing a statement."""
            if node is None:
                return None, None
            node_type = node.__class__.__name__
            if node_type not in ("Translate", "TranslateSay"):
                return node, None
            try:
                active_language = renpy.game.preferences.language
            except Exception:
                active_language = None
            language = getattr(node, "language", None)
            if language is not None:
                if language != active_language:
                    return None, "inactive_translation"
                if node_type == "Translate":
                    return self._first(getattr(node, "block", None)) or getattr(node, "next", None), None
                return node, None
            # Default Translate/TranslateSay are dispatch points even while a
            # translated language is active. The engine's dictionary lookup is
            # read-only; never call node.execute/predict/get_reachable here.
            script = getattr(getattr(renpy, "game", None), "script", None)
            translator = getattr(script, "translator", None)
            lookup = getattr(translator, "lookup_translate", None)
            identifier = getattr(node, "identifier", None)
            if callable(lookup) and isinstance(identifier, _lt_text_types) and identifier:
                try:
                    resolved = lookup(identifier, getattr(node, "alternate", None))
                    # Ren'Py 8.4+ returns (node, translated); Ren'Py 7/older 8
                    # return just the node. A tuple is not a script statement.
                    if isinstance(resolved, _lt_python_tuple) and len(resolved) == 2:
                        resolved = resolved[0]
                    if resolved is not None:
                        resolved_language = getattr(resolved, "language", None)
                        if resolved_language is not None and resolved_language != active_language:
                            return None, "inactive_translation"
                        return resolved, None
                except Exception:
                    return None, "translation_lookup_failed"
                return None, "translation_unavailable"
            if active_language is not None:
                return None, "translation_unavailable"
            if node_type == "Translate":
                return self._first(getattr(node, "block", None)) or getattr(node, "next", None), None
            return node, None

        def _script_index(self):
            try:
                active_language = renpy.game.preferences.language
            except Exception:
                active_language = None
            if (self.script_nodes is not None
                    and getattr(self, "_script_index_language", None) == active_language):
                return self.script_nodes, self.script_index_by_identity
            try:
                nodes = _lt_python_list(renpy.game.script.all_stmts)
            except Exception:
                nodes = []
            self.script_nodes = nodes
            self._script_index_language = active_language
            self.script_index_by_identity = _lt_python_dict(
                (id(node), index) for index, node in enumerate(nodes))

            inactive = self.inactive_translation_nodes
            inactive.clear()
            for root in nodes:
                node_type = root.__class__.__name__
                if (
                    not node_type.startswith("Translate")
                    or not hasattr(root, "language")
                    or getattr(root, "language", None) == active_language
                ):
                    continue
                if (getattr(root, "language", None) is None
                        and node_type in ("Translate", "TranslateSay")):
                    effective, unused_reason = self._effective_translation_node(root)
                    if effective is root or effective is self._first(getattr(root, "block", None)):
                        continue
                stack = [root]
                while stack:
                    node = stack.pop()
                    if node is None or id(node) in inactive:
                        continue
                    inactive.add(id(node))
                    block = getattr(node, "block", None)
                    if isinstance(block, (_lt_python_list, tuple)):
                        stack.extend(block)
                    for item in getattr(node, "items", ()):
                        try:
                            child_block = item[2]
                        except Exception:
                            continue
                        if isinstance(child_block, (_lt_python_list, tuple)):
                            stack.extend(child_block)
                    for pair in getattr(node, "entries", ()):
                        try:
                            child_block = pair[1]
                        except Exception:
                            continue
                        if isinstance(child_block, (_lt_python_list, tuple)):
                            stack.extend(child_block)
            return self.script_nodes, self.script_index_by_identity

        @staticmethod
        def _safe_text(value):
            if value is None:
                return None
            if isinstance(value, _lt_text_types):
                return value
            try:
                return _lt_text(value)
            except Exception:
                return None

        def _speaker_display(self, value):
            if isinstance(value, _lt_text_types):
                return value
            try:
                name = getattr(value, "name", None)
                return name if isinstance(name, _lt_text_types) else None
            except Exception:
                return None

        def _static_speaker_display(self, speaker_key):
            if not speaker_key:
                return "Narrator"
            if not isinstance(speaker_key, _lt_text_types):
                return None
            # A simple store lookup is side-effect free. Never evaluate dynamic
            # expressions such as speakers[current] or function calls here.
            identifier = speaker_key.replace("_", "a")
            if not identifier.isalnum() or speaker_key[0].isdigit():
                return None
            try:
                value = getattr(getattr(renpy, "store", None), speaker_key, None)
                display = self._speaker_display(value)
                # Keep the raw name template (for example "[player_name]").
                # Static prefetch must never interpolate future game state.
                return display if display else None
            except Exception:
                return None

        def _node_id(self, node, index_by_identity=None, suffix=None):
            if node is None:
                return None
            filename = self._safe_text(getattr(node, "filename", None))
            linenumber = self._safe_text(getattr(node, "linenumber", None))
            name = getattr(node, "name", None)
            if isinstance(name, (tuple, _lt_python_list)):
                parts = [self._safe_text(part) for part in name]
                name = ":".join([part for part in parts if part is not None])
            else:
                name = self._safe_text(name)
            pieces = []
            if filename:
                pieces.append(filename.replace("\\", "/"))
            if linenumber:
                pieces.append(linenumber)
            if name:
                pieces.append(name)
            if not pieces and index_by_identity is not None:
                index = index_by_identity.get(id(node))
                if index is not None:
                    pieces.append("stmt:" + self._safe_text(index))
            if not pieces:
                return None
            value = ":".join(pieces)
            return self._bounded_path(value + suffix if suffix else value)

        def _entry_context(self, node_id):
            return self._native_context("renpy:" + node_id if node_id else None)

        def _source_layer_menu_text(self, text):
            language = getattr(self, "source_renpy_language", "")
            if (self.source_language.lower() == "auto"
                    and (getattr(self, "auto_source", "") not in ("en", "ja")
                         or getattr(self, "_auto_language_switched", False))):
                preferences = getattr(getattr(renpy, "game", None), "preferences", None)
                language = getattr(preferences, "language", None) if preferences is not None else None
            bundled = getattr(self, "bundled_native_language", "")
            if bundled and self._native_target_layer_active():
                language = bundled
            if not language or not isinstance(text, _lt_text_types):
                return text
            try:
                translate = getattr(getattr(renpy, "translation", None), "translate_string", None)
                if callable(translate):
                    # This is the actual source-layer ID supplied by the loader,
                    # never a guess from a language code or the active Chinese UI.
                    value = translate(text, language=language)
                    if isinstance(value, _lt_text_types) and "\x00" not in value:
                        return self._source_layer_visible_text(value, mapped=value != text)
            except Exception:
                pass
            return self._source_layer_visible_text(text)

        def _source_layer_visible_text(self, text, mapped=False):
            # Partial native packs can expose a base-language UI string. Use
            # exact native table matches only, with the original controls intact.
            source = getattr(self, "source_renpy_language", "")
            if getattr(self, "_auto_language_switched", False) and not self._native_target_layer_active():
                return text
            resolved = getattr(self, "auto_source", "") or self.source_language.lower()
            japanese = resolved == "ja"
            # A screen may interpolate a Latin-script base label after native
            # translation. Explicit English has no AUTO hint. Only try the
            # selected exact English table while that layer is actually active.
            selected_english = (source and not mapped and self.source_language.lower() in ("en", "en-us", "en-gb")
                                and source.lower() in ("english", "en", "eng", "en_us", "en_gb")
                                and self._native_source_layer() == source)
            if (not source or (getattr(self, "native_language", "")
                               and not self._native_target_layer_active())
                    or not (resolved.startswith("en") or japanese)
                    or not isinstance(text, _lt_text_types) or not text.strip()
                    or (not getattr(self, "auto_source", "") and not japanese and not selected_english
                        and re.search(u"[\u0400-\u052f]", text) is None)
                    or (self._already_chinese(text) and not re.search(u"[\u3040-\u30ff]", text))):
                return text
            try:
                translate = getattr(getattr(renpy, "translation", None), "translate_string", None)
                if not callable(translate):
                    return text
                plain = text.strip()
                value = translate(text, language=source)
                if value == text and plain != text:
                    value = translate(plain, language=source)
                if (not isinstance(value, _lt_text_types) or not value.strip()
                        or len(value) > 50000 or "\x00" in value
                        or (japanese and not re.search(u"[\u3040-\u30ff\u3400-\u9fff]", value))
                        or (not japanese and (re.search(u"[A-Za-z]", value) is None
                            or re.search(u"[\u0400-\u052f\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]", value)))
                        or self._ui_tag_signature(plain) is None
                        or self._ui_tag_signature(plain) != self._ui_tag_signature(value)
                        or sorted(re.findall(r"\[[^\[\]\r\n]+\]", plain))
                            != sorted(re.findall(r"\[[^\[\]\r\n]+\]", value))):
                    return text
                return self._ui_restore_spacing(text, value)
            except Exception:
                return text

        def _node_entries(self, node, branch_path, index_by_identity):
            node, unused_reason = self._effective_translation_node(node)
            if node is None:
                return []
            node_type = node.__class__.__name__
            if node_type in ("Say", "TranslateSay"):
                text = getattr(node, "what", None)
                if isinstance(text, _lt_text_types) and text and "\x00" not in text:
                    node_id = self._node_id(node, index_by_identity, "#say")
                    speaker_key = self._safe_text(getattr(node, "who", None))
                    return [{
                        "kind": "dialogue",
                        "text": text,
                        "context": self._entry_context(node_id),
                        "speaker_key": speaker_key or "narrator",
                        "speaker_display": self._static_speaker_display(speaker_key),
                        "node_id": node_id,
                        "branch_path": self._bounded_path(branch_path),
                    }]
                return []
            if node_type != "Menu":
                return []
            entries = []
            narration = []
            config = getattr(renpy, "config", None)
            for index, item in enumerate(getattr(node, "items", ())):
                try:
                    label = self._source_layer_menu_text(item[0])
                    block = item[2]
                except Exception:
                    continue
                if isinstance(label, _lt_text_types) and label and "\x00" not in label:
                    if block is None and getattr(config, "narrator_menu", False):
                        narration.append(label)
                        continue
                    kind = "menu"
                    node_id = self._node_id(node, index_by_identity, "#menu:" + str(index))
                    entries.append({
                        "kind": kind,
                        "text": label,
                        "context": self._entry_context(node_id),
                        "speaker_key": None,
                        "speaker_display": None,
                        "node_id": node_id,
                        "branch_path": self._derive_path(branch_path, "/menu:" + str(index)),
                    })
            if narration:
                node_id = self._node_id(node, index_by_identity, "#menu:narration")
                entries.insert(0, {
                    "kind": "dialogue", "text": "\n".join(narration),
                    "context": self._entry_context(node_id),
                    "speaker_key": None, "speaker_display": None,
                    "node_id": node_id,
                    "branch_path": self._derive_path(branch_path, "/menu:narration"),
                })
            return entries

        def _visible_dialogue_entry(self, node, visible_text, speaker_display,
                                    index_by_identity):
            raw = visible_text
            speaker_key = None
            node_id = None
            node_type = node.__class__.__name__ if node is not None else None
            if node_type in ("Say", "TranslateSay"):
                speaker_key = self._safe_text(getattr(node, "who", None))
                template = getattr(node, "what", None)
                # Ren'Py's extend renders the preceding line and this fragment
                # together. Reuse the location, but translate the shown text.
                if (speaker_key != "extend" and isinstance(template, _lt_text_types)
                        and template and "\x00" not in template):
                    raw = template
                node_id = self._node_id(node, index_by_identity, "#say")
            elif node_type == "Menu":
                config = getattr(renpy, "config", None)
                narration = []
                if getattr(config, "narrator_menu", False):
                    for item in getattr(node, "items", ()):
                        try:
                            label, block = item[0], item[2]
                        except Exception:
                            continue
                        if block is None and isinstance(label, _lt_text_types) and label:
                            narration.append(label)
                if narration:
                    raw = "\n".join(narration)
                    node_id = self._node_id(node, index_by_identity, "#menu:narration")
            elif node_type == "UserStatement" and getattr(node, "translation_relevant", False):
                node_id = self._node_id(node, index_by_identity, "#say")
            if speaker_key:
                resolved_speaker_key = speaker_key
            elif node_type in ("Say", "TranslateSay"):
                resolved_speaker_key = "narrator"
            elif speaker_display:
                resolved_speaker_key = "dynamic"
            else:
                resolved_speaker_key = "narrator"
            return {
                "kind": "dialogue", "text": raw,
                "context": self._entry_context(node_id),
                "speaker_key": resolved_speaker_key,
                "speaker_display": speaker_display or self._static_speaker_display(speaker_key),
                "node_id": node_id, "branch_path": self._bounded_path("current"),
            }

        @staticmethod
        def _first(block):
            try:
                return block[0] if block else None
            except Exception:
                return None

        def _lookup_static_target(self, node, attribute):
            if getattr(node, "expression", False):
                return None
            target = getattr(node, attribute, None)
            if not isinstance(target, _lt_text_types) or not target:
                return None
            script = getattr(getattr(renpy, "game", None), "script", None)
            try:
                lookup = getattr(script, "lookup_or_none", None)
                if callable(lookup):
                    return lookup(target)
            except Exception:
                pass
            try:
                return script.lookup(target)
            except Exception:
                return None

        def _reachable_edges(self, node, branch_path):
            node_type = node.__class__.__name__
            if node_type in ("Translate", "TranslateSay"):
                effective, unused_reason = self._effective_translation_node(node)
                if effective is None:
                    return []
                if effective is not node:
                    return [(effective, self._bounded_path(branch_path))]
            candidates = []
            if node_type == "Menu":
                for index, item in enumerate(getattr(node, "items", ())):
                    try:
                        block = item[2]
                    except Exception:
                        continue
                    candidates.append((self._first(block), self._derive_path(branch_path, "/menu:" + str(index))))
                candidates.append((getattr(node, "next", None), self._derive_path(branch_path, "/menu:fallthrough")))
            elif node_type == "If":
                for index, pair in enumerate(getattr(node, "entries", ())):
                    try:
                        condition, block = pair[0], pair[1]
                    except Exception:
                        continue
                    candidates.append((self._first(block), self._derive_path(branch_path, "/if:" + str(index))))
                    if condition == "True":
                        break
                else:
                    candidates.append((getattr(node, "next", None), self._derive_path(branch_path, "/if:fallthrough")))
            elif node_type == "While":
                candidates.append((self._first(getattr(node, "block", None)), self._derive_path(branch_path, "/while:body")))
                if getattr(node, "condition", None) != "True":
                    candidates.append((getattr(node, "next", None), self._derive_path(branch_path, "/while:exit")))
            elif node_type == "Call":
                candidates.append((self._lookup_static_target(node, "label"), self._derive_path(branch_path, "/call")))
                candidates.append((getattr(node, "next", None), self._derive_path(branch_path, "/call:return")))
            elif node_type == "Jump":
                candidates.append((self._lookup_static_target(node, "target"), self._derive_path(branch_path, "/jump")))

            try:
                reachable = node.get_reachable()
            except Exception:
                reachable = [getattr(node, "next", None)]
            for target in reachable or ():
                # Sequential edges remain in the same branch. Growing the path
                # once per statement wastes a large part of a 600-line request.
                candidates.append((target, self._bounded_path(branch_path)))

            unique = []
            seen = _lt_python_set()
            for target, path in candidates:
                if target is None or id(target) in seen:
                    continue
                seen.add(id(target))
                unique.append((target, path))
            return unique

        def _build_background_catalog(self, current_node, current_text,
                                      speaker_display=None, include_fallback=True,
                                      node_limit=None):
            nodes, index_by_identity = self._script_index()
            entries = []
            if isinstance(current_text, _lt_text_types) and current_text and "\x00" not in current_text:
                entries.append(self._visible_dialogue_entry(
                    current_node, current_text, speaker_display, index_by_identity))

            seen_nodes = _lt_python_set()
            roots = [(current_node, self._bounded_path("current"))]
            if include_fallback:
                roots.extend(
                    (node, self._derive_path("fallback", ":" + str(index)))
                    for index, node in enumerate(nodes))
            for root, root_path in roots:
                if root is None or id(root) in seen_nodes:
                    continue
                stack = [(root, root_path)]
                while stack:
                    if node_limit is not None and len(seen_nodes) >= node_limit:
                        break
                    node, branch_path = stack.pop()
                    node, unused_reason = self._effective_translation_node(node)
                    if node is None or id(node) in seen_nodes:
                        continue
                    seen_nodes.add(id(node))
                    if id(node) in self.inactive_translation_nodes:
                        continue
                    entries.extend(self._node_entries(node, branch_path, index_by_identity))
                    edges = self._reachable_edges(node, branch_path)
                    for edge in reversed(edges):
                        stack.append(edge)

            unique = []
            seen = _lt_python_set()
            for entry in entries:
                key = self._cache_key(entry["kind"], entry["text"], entry.get("context"))
                if key in seen:
                    continue
                seen.add(key)
                unique.append(entry)
            return unique

        def _next_background_entry(self):
            if self.background_priority_cursor < len(self.background_priority_entries):
                entry = self.background_priority_entries[self.background_priority_cursor]
                self.background_priority_cursor += 1
                return entry
            if self.background_cursor < len(self.background_entries):
                entry = self.background_entries[self.background_cursor]
                if self._clock() < entry.get("retry_not_before", 0.0):
                    return None
                self.background_cursor += 1
                try:
                    self.background_retry_keys.discard(self._cache_key(
                        entry["kind"], entry["text"], entry.get("context")))
                except Exception:
                    pass
                return entry
            return None

        def _queue_next_background_batch(self):
            if len(self.background_pending_ids) > self.background_refill_low_watermark:
                return
            while len(self.background_pending_ids) < self.background_batch_limit:
                entry = self._next_background_entry()
                if entry is None:
                    break
                request_id = self._request(
                    entry["kind"], entry["text"], entry.get("context"),
                    entry.get("speaker_key"), entry.get("speaker_display"),
                    entry.get("node_id"), entry.get("branch_path"),
                    "background")
                if request_id is not None:
                    self.background_pending_ids.add(request_id)

        def _start_static_script_scan(self):
            if self.directory_mode:
                self.background_started = True
                return
            if self.background_started:
                return
            self.outbound.put({
                "type": "bridge_status",
                "id": "0",
                "kind": "status",
                "text": "Ren'Py 桥已连接；正在直接分析全脚本文本，无需等待对白。",
            })
            catalog = self._build_background_catalog(
                self._current_ast_node(), None, include_fallback=True)
            self.background_entries = catalog
            self.background_cursor = 0
            self.background_started = True
            self.outbound.put({
                "type": "bridge_status",
                "id": "0",
                "kind": "status",
                "text": "Ren'Py 全脚本已扫描 " + str(len(catalog))
                        + " 条；开始每批最多600条连续翻译并写入缓存。",
            })
            self._queue_next_background_batch()

        def _route_sequential_user_statement(self, node):
            # These are engine-owned statements represented by UserStatement in
            # both Ren'Py 7 and 8. Read parser metadata, never invoke a registered
            # execute/predict/next callback or evaluate an audio expression.
            parsed = getattr(node, "parsed", None)
            if not isinstance(parsed, (_lt_python_tuple, _lt_python_list)) or not parsed:
                return False
            name = parsed[0]
            if not isinstance(name, (_lt_python_tuple, _lt_python_list)):
                return False
            name = tuple(name)
            return name in (
                ("pause",), ("window", "hide"), ("window", "show"),
                ("window", "auto"), ("show", "screen"), ("hide", "screen"),
                ("voice",), ("voice", "sustain"),
                ("nvl", "clear"), ("nvl", "show"), ("nvl", "hide"),
                ("play",), ("play", "sound"), ("play", "music"),
                ("queue",), ("queue", "sound"), ("queue", "music"),
                ("stop",), ("stop", "sound"), ("stop", "music"))

        def _route_python_flow(self, node):
            source = getattr(getattr(node, "code", None), "source", None)
            if not isinstance(source, _lt_text_types) or not source or len(source) > 8192:
                return "opaque_statement"
            try:
                tree = ast.parse(source.strip())
                safe_calls = _lt_python_set((
                    "renpy.pause", "renpy.with_statement", "renpy.show", "renpy.hide",
                    "renpy.scene", "renpy.show_screen", "renpy.hide_screen", "renpy.notify", "renpy.say",
                    "renpy.music.play", "renpy.music.stop", "renpy.music.queue",
                    "renpy.music.set_volume", "renpy.sound.play", "renpy.sound.stop",
                    "renpy.sound.queue", "renpy.sound.set_volume", "renpy.movie_cutscene",
                    "renpy.block_rollback", "renpy.fix_rollback", "renpy.checkpoint", "voice"))
                uncertain = False
                for item in ast.walk(tree):
                    kind = item.__class__.__name__
                    if kind in ("Import", "ImportFrom", "Raise", "Exec", "Yield",
                                "YieldFrom", "Await", "Return", "Break", "Continue",
                                "With", "Try", "TryExcept", "TryFinally", "FunctionDef",
                                "AsyncFunctionDef", "ClassDef", "Lambda"):
                        return "opaque_statement"
                    if isinstance(item, ast.Call):
                        parts = []
                        target = item.func
                        while isinstance(target, ast.Attribute):
                            parts.insert(0, target.attr)
                            target = target.value
                        if isinstance(target, ast.Name):
                            parts.insert(0, target.id)
                        else:
                            return "opaque_statement"
                        call_name = ".".join(parts)
                        if call_name == "renpy.end_replay":
                            if getattr(getattr(renpy, "store", None), "_in_replay", None):
                                return "replay_boundary"
                            continue
                        if call_name not in safe_calls:
                            # Explicit control transfer and dynamic invocation are
                            # barriers. Ordinary custom helpers may also transfer
                            # control internally, so their continuation is only a
                            # small speculative text window, never a verified path.
                            if (parts[0] in ("renpy", "eval", "exec", "execfile", "getattr", "globals", "locals")
                                    or parts[-1] in ("jump", "call", "call_screen", "call_in_new_context",
                                        "invoke_in_new_context", "load", "quit", "full_restart")):
                                return "dynamic_python"
                            uncertain = True
                return "speculative_python" if uncertain else None
            except Exception:
                return "opaque_statement"

        def _route_prediction_edges(self, node, branch_path, return_stack, limit):
            node_type = node.__class__.__name__
            next_node = getattr(node, "next", None)
            edges = []
            reason = None

            def append(target, suffix=None, stack=None):
                if target is not None and len(edges) < limit:
                    path = self._derive_path(branch_path, suffix) if suffix else branch_path
                    edges.append((target, path, return_stack if stack is None else stack))

            if node_type in ("Jump", "Call"):
                if getattr(node, "expression", False):
                    return [], "dynamic_target"
                attribute = "target" if node_type == "Jump" else "label"
                target = self._lookup_static_target(node, attribute)
                if target is None:
                    return [], "unknown_target"
                if node_type == "Call":
                    if len(return_stack) >= 8:
                        return [], "call_depth_limit"
                    append(target, "/call", return_stack + (next_node,))
                else:
                    append(target, "/jump")
            elif node_type == "Return":
                if return_stack and return_stack[-1] is not None:
                    append(return_stack[-1], "/return", return_stack[:-1])
                else:
                    # A prediction starting inside an already active callee has
                    # no verified caller address. Do not guess a physical next.
                    reason = "unknown_return"
            elif node_type == "Menu":
                items = getattr(node, "items", ())
                for index, item in enumerate(items):
                    if index >= limit:
                        reason = "branch_limit"
                        break
                    try:
                        block = item[2]
                    except Exception:
                        continue
                    append(self._first(block), "/menu:" + str(index))
                # Menu continuations are already linked from each selected block.
                # Adding node.next here would bypass the choice's own dialogue.
            elif node_type == "If":
                has_else = False
                for index, pair in enumerate(getattr(node, "entries", ())):
                    if index >= limit:
                        reason = "branch_limit"
                        break
                    try:
                        condition, block = pair[0], pair[1]
                    except Exception:
                        continue
                    append(self._first(block) or next_node, "/if:" + str(index))
                    if condition == "True":
                        has_else = True
                        break
                if not has_else and reason is None:
                    append(next_node, "/if:fallthrough")
            elif node_type == "While":
                append(self._first(getattr(node, "block", None)), "/while:body")
                if getattr(node, "condition", None) != "True":
                    append(next_node, "/while:exit")
            elif node_type == "Label":
                append(self._first(getattr(node, "block", None)) or next_node)
            elif node_type in ("Translate", "TranslateBlock"):
                try:
                    active_language = renpy.game.preferences.language
                except Exception:
                    active_language = None
                if getattr(node, "language", None) != active_language:
                    return [], "inactive_translation"
                append(self._first(getattr(node, "block", None)) or next_node)
            elif node_type in (
                    "Say", "TranslateSay", "Pass", "Scene", "Show",
                    "Hide", "With", "Define", "Default", "Image", "Transform",
                    "Style", "Camera", "Pause", "EndTranslate", "Init", "Screen"):
                append(next_node)
            elif node_type == "UserStatement" and self._route_sequential_user_statement(node):
                append(next_node)
            elif node_type == "UserStatement" and getattr(node, "parsed", None):
                # Screens/custom statements may return or jump through actions.
                # The physical continuation is a bounded candidate, not proof of
                # which button the user will click. Never invoke their callbacks.
                reason = "speculative_statement"
                append(next_node)
            elif node_type == "Python":
                reason = self._route_python_flow(node)
                if reason in (None, "speculative_python"):
                    append(next_node)
            else:
                # Python and user statements may transfer control themselves.
                # Do not execute them, call get_reachable(), or guess their target.
                reason = "opaque_statement"
            return edges, reason

        def _route_prediction_entries(self, node, branch_path, limit):
            if node.__class__.__name__ == "UserStatement" and getattr(node, "translation_relevant", False):
                # Extract only a declared translatable, single literal candidate.
                # Never invoke custom translation_strings/execute callbacks.
                try:
                    import io
                    import tokenize
                    line = getattr(node, "line", "")
                    if not isinstance(line, _lt_text_types) or len(line) > 8192:
                        return []
                    literals = [ast.literal_eval(token[1]) for token in tokenize.generate_tokens(io.StringIO(line).readline)
                                if token[0] == tokenize.STRING]
                    if len(literals) == 1 and self._eligible_ui_text(literals[0]):
                        node_id = self._node_id(node, {}, "#say")
                        return [{"kind": "dialogue", "text": literals[0], "node_id": node_id,
                            "context": self._entry_context(node_id), "branch_path": branch_path,
                            "confidence": "candidate"}]
                except Exception:
                    pass
                return []
            if node.__class__.__name__ != "Menu":
                return self._node_entries(node, branch_path, {})
            # The old _node_entries builds every menu caption before a caller can
            # bound the result. Bound both traversal and allocation here instead.
            entries = []
            narration = []
            config = getattr(renpy, "config", None)
            for index, item in enumerate(getattr(node, "items", ())):
                if index >= limit:
                    break
                try:
                    text, block = self._source_layer_menu_text(item[0]), item[2]
                except Exception:
                    continue
                if not isinstance(text, _lt_text_types) or not text or "\x00" in text:
                    continue
                if block is None and getattr(config, "narrator_menu", False):
                    # Long captions are filtered by the serialized byte budget.
                    # Keep them separate here to avoid an unbounded joined value.
                    narration.append(text)
                    continue
                node_id = self._node_id(node, {}, "#menu:" + str(index))
                entries.append({
                    "kind": "menu", "text": text,
                    "context": self._entry_context(node_id),
                    "speaker_key": None, "speaker_display": None,
                    "node_id": node_id,
                    "branch_path": self._derive_path(branch_path, "/menu:" + str(index)),
                })
            if narration:
                # Do not concatenate large source strings before enforcing a bound.
                total_chars = sum(len(value) for value in narration)
                if total_chars <= 8192:
                    node_id = self._node_id(node, {}, "#menu:narration")
                    entries.insert(0, {
                        "kind": "dialogue", "text": "\n".join(narration),
                        "context": self._entry_context(node_id),
                        "speaker_key": None, "speaker_display": None,
                        "node_id": node_id,
                        "branch_path": self._derive_path(branch_path, "/menu:narration"),
                    })
            return entries[:limit]

        @staticmethod
        def _media_path(value):
            if not isinstance(value, _lt_text_types) or not value or len(value) > 512:
                return None
            value = value.replace("\\", "/")
            if (value != value.strip() or value.startswith("/")
                    or any(ord(c) < 32 or 127 <= ord(c) <= 159 or c in ':*?"<>|[]' for c in value)
                    or any(part in ("", ".", "..") for part in value.split("/"))):
                return None
            return value

        def _media_displayable(self, value, seen=None, depth=0):
            """Read already resolved built-in fields; never evaluate game code."""
            if value is None or depth >= 8:
                return None
            seen = _lt_python_set() if seen is None else seen
            if id(value) in seen:
                return None
            seen.add(id(value))
            display = getattr(renpy, "display", None)
            im = getattr(display, "im", None)
            images = getattr(display, "image", None)
            video = getattr(display, "video", None)
            motion = getattr(display, "motion", None)
            value_type = type(value)
            transforms = tuple(candidate for candidate in (
                getattr(motion, "Transform", None), getattr(motion, "ATLTransform", None),
                getattr(getattr(renpy, "atl", None), "ATLTransform", None)) if candidate is not None)
            if value_type not in (getattr(im, "Image", None), getattr(images, "ImageReference", None),
                                  getattr(video, "Movie", None)) + transforms:
                return None
            fields = getattr(value, "__dict__", {})
            if value_type is getattr(im, "Image", None):
                path = self._media_path(fields.get("filename"))
                if path and path.lower().endswith((".png", ".jpg", ".jpeg", ".webp", ".bmp", ".avif")):
                    return "image", path
            elif value_type is getattr(video, "Movie", None):
                if any(fields.get(name) for name in ("play_callback", "mask", "side_mask")):
                    return None
                path = self._media_path(fields.get("_original_play") or fields.get("_play"))
                if path and path.lower().endswith((".webm", ".mp4", ".ogv", ".mkv", ".avi", ".mov", ".mpg", ".mpeg")):
                    return "video", path
            elif value_type is getattr(images, "ImageReference", None):
                target = fields.get("target")
                if target is None:
                    name = fields.get("name")
                    target = self._media_named_displayable(name)
                    if target is None and not isinstance(name, _lt_text_types + (tuple, _lt_python_list)):
                        target = name
                return self._media_displayable(target, seen, depth + 1)
            elif value_type in transforms:
                return self._media_displayable(fields.get("child"), seen, depth + 1)
            return None

        @staticmethod
        def _media_named_displayable(name):
            if isinstance(name, _lt_text_types):
                name = tuple(name.split())
            if (not isinstance(name, (tuple, _lt_python_list)) or not name or len(name) > 32
                    or any(not isinstance(part, _lt_text_types) or not part or len(part) > 256 for part in name)):
                return None
            registry = getattr(getattr(getattr(renpy, "display", None), "image", None), "images", None)
            if isinstance(registry, _lt_python_dict):
                return registry.get(tuple(name))
            return None

        def _append_route_media(self, output, value, node, branch_path, position):
            if len(output) >= 96 or not 0 <= position <= 30:
                return
            resource = self._media_displayable(value)
            node_id = self._node_id(node, {}, "#media")
            if resource is None or not node_id:
                return
            kind, path = resource
            item = {"assetKey": kind + ":" + path, "path": path, "kind": kind,
                    "nodeId": node_id[:256], "branchPath": branch_path[:256], "position": position}
            if item not in output:
                output.append(item)

        def _current_route_media(self, current_node, output):
            try:
                layers = renpy.game.context().scene_lists.layers
                for entry in layers.get("master", ())[:32]:
                    self._append_route_media(output, entry.displayable, current_node, "current", 0)
            except Exception:
                pass

        def _node_route_media(self, node, branch_path, position, output):
            if node.__class__.__name__ not in ("Scene", "Show"):
                return
            spec = getattr(node, "imspec", None)
            if not isinstance(spec, (tuple, _lt_python_list)):
                return
            if len(spec) in (6, 7):
                name, expression, unused_tag, unused_at, layer = spec[:5]
                if expression is not None:
                    return
            elif len(spec) == 3:
                name, unused_at, layer = spec
            else:
                return
            if layer not in (None, "master"):
                return
            self._append_route_media(output, self._media_named_displayable(name), node, branch_path, position)

        def _route_active_return_stack(self, current_node):
            # Starting a prediction inside a called label needs the real caller.
            # Snapshot names only; lookup_return() can pop/mutate engine state.
            try:
                if self._current_ast_node() is not current_node:
                    return ()
                names = renpy.game.context().return_stack
                if not isinstance(names, (_lt_python_list, _lt_python_tuple)):
                    return ()
                lookup = renpy.game.script.lookup_or_none
                return tuple(lookup(name) for name in names[-8:])
            except Exception:
                return ()

        def _collect_route_prediction(self, current_node, maximum_texts=None,
                                      maximum_nodes=None, maximum_bytes=44 * 1024, media_out=None,
                                      state_out=None, _state=None):
            from collections import deque
            text_limit = 120 if self.local_translation else 33
            node_limit = 2048 if self.local_translation else 512
            maximum_texts = max(0, min(text_limit, text_limit if maximum_texts is None else maximum_texts))
            maximum_nodes = max(0, min(node_limit, node_limit if maximum_nodes is None else maximum_nodes))
            maximum_bytes = max(0, min(44 * 1024, maximum_bytes))
            if current_node is None or not maximum_nodes or not maximum_texts:
                return [], True, "unavailable"
            if media_out is not None:
                self._current_route_media(current_node, media_out)
            pending = (deque([(current_node, "current", self._route_active_return_stack(current_node), False)])
                if _state is None else _state["pending"])
            seen_states = _lt_python_set() if _state is None else _state["seen_states"]
            seen_entries = _lt_python_set() if _state is None else _state["seen_entries"]
            entries = []
            total_bytes = 2
            stop_reason = None
            speculative_count = 0
            visited = 0
            resumable = True
            while pending and visited < maximum_nodes and len(seen_states) < 8192:
                node, branch_path, return_stack, speculative = pending.popleft()
                if speculative and speculative_count >= 6:
                    stop_reason = stop_reason or "speculative_limit"
                    resumable = False
                    continue
                is_current = node is current_node
                node, translation_reason = self._effective_translation_node(node)
                stop_reason = stop_reason or translation_reason
                if translation_reason:
                    resumable = False
                if node is None:
                    continue
                state = (id(node), tuple(id(v) for v in return_stack))
                if state in seen_states:
                    continue
                seen_states.add(state)
                visited += 1
                if not is_current:
                    if media_out is not None and not speculative:
                        self._node_route_media(node, branch_path, len(entries) + 1, media_out)
                    for entry in self._route_prediction_entries(node, branch_path, maximum_texts - len(entries)):
                        text = entry.get("text")
                        if not isinstance(text, _lt_text_types) or not text or "\x00" in text:
                            continue
                        if len(text) > 8192:
                            stop_reason = stop_reason or "text_byte_limit"
                            resumable = False
                            continue
                        entry = _lt_python_dict(entry)
                        entry_candidate = speculative or entry.get("confidence") == "candidate"
                        if entry_candidate and speculative_count >= 6:
                            break
                        entry["confidence"] = "candidate" if entry_candidate else "static"
                        if entry_candidate:
                            stop_reason = stop_reason or "speculative_statement"
                            resumable = False
                        for field, bound in (("speaker_key", 128), ("speaker_display", 256),
                                             ("node_id", 256), ("branch_path", 256), ("context", 2048)):
                            metadata = entry.get(field)
                            if isinstance(metadata, _lt_text_types) and len(metadata) > bound:
                                entry[field] = metadata[:bound]
                        key = self._cache_key(entry["kind"], text, entry.get("context"))
                        if key in seen_entries:
                            continue
                        payload_size = len(json.dumps(entry, ensure_ascii=False).encode("utf-8")) + 2
                        if total_bytes + payload_size > maximum_bytes:
                            stop_reason = stop_reason or "byte_limit"
                            resumable = False
                            continue
                        seen_entries.add(key)
                        entries.append(entry)
                        speculative_count += 1 if entry_candidate else 0
                        total_bytes += payload_size
                # Snapshot the successor before yielding the page, so no line is
                # lost at a page boundary. Conditions and game callbacks never run.
                edges, reason = self._route_prediction_edges(node, branch_path, return_stack, min(33, maximum_nodes))
                uncertain = (len(edges) > 1 or node.__class__.__name__ in ("Menu", "If", "While")
                    or reason in ("speculative_python", "speculative_statement"))
                stop_reason = stop_reason or reason or ("speculative_branch" if uncertain else None)
                if reason or uncertain or speculative:
                    resumable = False
                for target, path, stack in edges:
                    target_state = (id(target), tuple(id(v) for v in stack))
                    if len(pending) >= maximum_nodes:
                        resumable = False
                        stop_reason = stop_reason or "branch_limit"
                        break
                    if target_state not in seen_states:
                        pending.append((target, path, stack, speculative or uncertain))
                if len(entries) >= maximum_texts:
                    stop_reason = stop_reason or "text_limit"
                    break
            if pending:
                stop_reason = stop_reason or "node_limit"
            if state_out is not None and pending and resumable and len(pending) == 1 and len(seen_states) < 8192:
                state_out.update(pending=pending, seen_states=seen_states, seen_entries=seen_entries)
            return entries, stop_reason is not None, stop_reason or "complete"

        def _emit_route_prediction(self, message, state, current_node):
            self._language_identity(message)
            message["anchorContext"] = self._native_context(message.get("anchorContext")) or ""
            while len(json.dumps(message, ensure_ascii=False).encode("utf-8")) > 48 * 1024:
                if message.get("media"):
                    message["media"].pop()
                    continue
                if not message["entries"]:
                    return False
                message["entries"].pop()
                message["truncated"] = True
                message["reason"] = "byte_limit"
                state.clear()  # A removed line cannot be silently skipped by a cursor.
            message["cursor"] = ""
            if self.local_translation and state and message.get("page", 0) < 512:
                cursor = hashlib.sha256((message["anchorId"] + ":" + str(message.get("page", 0))).encode("utf-8")).hexdigest()
                message["cursor"] = cursor
                self._route_continuation = {"cursor": cursor, "state": state,
                    "node": current_node, "message": message}
            else:
                self._route_continuation = None
            self.outbound.put(message)
            return True

        def _report_route_prediction(self, current_node, capture_id, anchor_kind,
                                     anchor_text, anchor_context=None, anchor_location=None):
            if (not self.directory_mode or current_node is None
                    or not isinstance(capture_id, _lt_text_types) or not capture_id
                    or capture_id == getattr(self, "_last_route_prediction_capture", None)):
                return False
            self._last_route_prediction_capture = capture_id
            self._route_continuation = None
            self._route_continuation_reply = None
            try:
                media = []
                state = {}
                entries, truncated, reason = self._collect_route_prediction(current_node, media_out=media, state_out=state)
                message = {"type": "prediction", "version": 1,
                    "anchorId": capture_id, "anchorKind": anchor_kind,
                    "anchorText": anchor_text, "anchorContext": anchor_context or "",
                    "anchorLocation": anchor_location or "", "entries": entries,
                    "truncated": truncated, "reason": reason, "media": media, "page": 0}
                return self._emit_route_prediction(message, state, current_node)
            except Exception:
                return False

        def _continue_route_prediction(self, request):
            # This runs in the existing main-thread inbound drain. The host can
            # resume only an opaque frontier issued for the current real capture.
            if (not self.local_translation or not self.directory_mode
                    or getattr(self, "_reported_skipping", False) or not self._native_language_active()
                    or request.get("version") != 1):
                return False
            anchor_id, cursor, request_id = request.get("anchorId"), request.get("cursor"), request.get("id")
            if (anchor_id != getattr(self, "_last_route_prediction_capture", None)
                    or any(not isinstance(v, _lt_text_types) or not v or len(v) > 128 or "\x00" in v
                           for v in (cursor, request_id))):
                return False
            reply = getattr(self, "_route_continuation_reply", None)
            if reply and reply[0] == cursor and reply[1] == request_id:
                self.outbound.put(reply[2])
                return True
            continuation = getattr(self, "_route_continuation", None)
            if not continuation or continuation["cursor"] != cursor:
                return False
            try:
                state = {}
                entries, truncated, reason = self._collect_route_prediction(continuation["node"],
                    maximum_texts=30, maximum_nodes=256, state_out=state, _state=continuation["state"])
                old = continuation["message"]
                message = {key: old[key] for key in ("type", "version", "anchorId", "anchorKind",
                    "anchorText", "anchorContext", "anchorLocation")}
                message.update(entries=entries, truncated=truncated, reason=reason,
                    page=old.get("page", 0) + 1, requestId=request_id)
                success = self._emit_route_prediction(message, state, continuation["node"])
                if success:
                    self._route_continuation_reply = (cursor, request_id, message)
                return success
            except Exception:
                self._route_continuation = None
                return False


        def _start_background_prefetch(self, current_node, current_text, speaker_display=None):
            if self.directory_mode:
                return
            first_catalog = not self.background_started
            catalog = self._build_background_catalog(
                current_node, current_text, speaker_display,
                include_fallback=first_catalog,
                node_limit=None if first_catalog else self.background_reanchor_node_limit)
            if first_catalog:
                self.background_entries = catalog
                self.background_cursor = 0
            else:
                # Keep the full-game worklist in place. Only the bounded
                # current-route window is replaced, so advancing one line is
                # independent of the total script size.
                self.background_priority_entries = catalog
                self.background_priority_cursor = 0
            self.background_started = True
            self._queue_next_background_batch()

        def _submit_stable_text(self):
            now = self._clock()
            current = self.current_dialogue
            if current is not None:
                if (current.get("deferred_cache_ready")
                        or now - current.get("stable_since", now) >= self.stable_delay):
                    cached = self._cached("dialogue", current["source"], current.get("context"))
                    if (cached is not None
                            and cached != current.get("translation")
                            and not current.get("binding_stale")):
                        applied, unused_reason = self._apply_dialogue(current, cached)
                        if applied:
                            current["translation_applied"] = True
                        retry_ack = current.get("pending_apply_ack")
                        if applied and isinstance(retry_ack, _lt_python_dict):
                            self._report_translation_applied(
                                retry_ack["id"], retry_ack["kind"],
                                retry_ack["text"], retry_ack.get("context"),
                                "applied", 1, 1, 0, "applied")
                            current.pop("pending_apply_ack", None)
                    if (
                        not current.get("requested")
                        and now >= current.get("retry_not_before", 0.0)
                    ):
                        current["id"] = self._request(
                            "dialogue", current["source"], current.get("context"),
                            current.get("speaker_key"), current.get("speaker_display"),
                            current.get("node_id"), current.get("branch_path"),
                            "live")
                        current["requested"] = True

            for key, waiting in list(self.menu_waiting.items()):
                cached = self._cached("menu", waiting["source"], waiting.get("context"))
                if cached is not None:
                    self._apply_message({
                        "type": "translation",
                        "id": waiting.get("id") or "cache",
                        "kind": "menu",
                        "text": waiting["source"],
                        "context": waiting.get("context"),
                        "translation": cached,
                    })
                elif (
                    not waiting.get("requested")
                    and now - waiting.get("stable_since", now) >= self.stable_delay
                    and now >= waiting.get("retry_not_before", 0.0)
                ):
                    waiting["id"] = self._request(
                        "menu", waiting["source"], waiting.get("context"),
                        None, None, waiting.get("node_id"), waiting.get("branch_path"),
                        "live")
                    waiting["requested"] = True
            # Keep the bounded background window full. A failed item remains
            # at the cursor until its short retry delay expires; the periodic
            # pump resumes it automatically without waiting for every other
            # request in the window to finish.
            for binding in list(self.ui_bindings.values()):
                if (binding.get("kind") == "menu" and not binding.get("requested")
                        and self._screen_menu_binding_active(binding)
                        and now - binding.get("stable_since", now) >= self.stable_delay
                        and now - binding.get("last_seen_at", 0.0) <= self.capture_heartbeat_visible_ttl
                        and now >= binding.get("retry_not_before", 0.0)):
                    self._request("menu", binding["source"], binding.get("context"), None, None,
                                  binding.get("node_id"), "current/menu", "live")
                    binding["requested"] = True
            self._queue_next_background_batch()

        def _heartbeat_visible_untranslated(self):
            if not self.directory_mode:
                return
            now = self._clock()
            sent = 0

            current = self.current_dialogue
            if (current is not None
                    and self._cached(
                        "dialogue", current.get("source"),
                        current.get("context")) is None
                    and now >= current.get("next_capture_at", 0.0)):
                self._report_capture(
                    "dialogue", current.get("source"), current.get("context"),
                    current.get("speaker_key"), current.get("speaker_display"),
                    current.get("node_id"), current.get("branch_path"))
                current["next_capture_at"] = now + self.capture_heartbeat_interval
                sent += 1

            for waiting in list(self.menu_waiting.values()):
                if sent >= self.capture_heartbeat_limit:
                    break
                if (self._cached(
                        "menu", waiting.get("source"),
                        waiting.get("context")) is not None
                        or now < waiting.get("next_capture_at", 0.0)):
                    continue
                self._report_capture(
                    "menu", waiting.get("source"), waiting.get("context"),
                    None, None, waiting.get("node_id"),
                    waiting.get("branch_path"))
                waiting["next_capture_at"] = now + self.capture_heartbeat_interval
                sent += 1

            for binding in list(self.ui_bindings.values()):
                if sent >= self.capture_heartbeat_limit:
                    break
                reference = binding.get("ref")
                widget = reference() if callable(reference) else None
                source = binding.get("source")
                if binding.get("kind") == "dialogue":
                    continue  # History is refreshed on cache changes only.
                menu_binding = binding.get("kind") == "menu"
                cached = (self._cached(binding["kind"], source, binding.get("context"))
                          if binding.get("kind") in ("menu", "name") else self._cached_ui(source, binding.get("system_menu", False)))
                if (menu_binding and widget is not None and cached is not None
                        and cached != binding.get("translation") and now >= binding.get("retry_not_before", 0.0)
                        and self._screen_menu_binding_active(binding)
                        and self._ui_current_text(widget) == binding.get("expected")):
                    binding["retry_not_before"] = now + self.failed_retry_delay
                    self._apply_ui_binding(binding, cached)
                    sent += 1
                    continue
                if (widget is None or not isinstance(source, _lt_text_types)
                        or not source
                        or (not menu_binding and now - binding.get("last_seen_at", 0.0)
                            > self.capture_heartbeat_visible_ttl)
                        or now < binding.get("next_capture_at", 0.0)
                        or cached is not None
                        or (menu_binding and not self._screen_menu_binding_active(binding))
                        or self._ui_current_text(widget) != binding.get("expected")):
                    continue
                self._report_capture(
                    "menu" if menu_binding else binding.get("kind", "ui"), source,
                    binding.get("context") if menu_binding else None, None, None,
                    binding.get("node_id") or "renpy-visible-ui-heartbeat", "current-screen")
                binding["next_capture_at"] = now + self.capture_heartbeat_interval
                sent += 1

        @staticmethod
        def _expand_translation(text):
            try:
                substitutions = getattr(renpy, "substitutions", None)
                substitute = getattr(substitutions, "substitute", None)
                if not callable(substitute):
                    return text
                try:
                    value = substitute(text, scope=None, force=False, translate=False)
                except TypeError:
                    value = substitute(text, scope=None, force=False)
                if isinstance(value, tuple):
                    return value[0]
                return value if isinstance(value, _lt_text_types) else text
            except Exception:
                return text

        @staticmethod
        def _ui_current_text(widget):
            try:
                values = getattr(widget, "text", None)
                if (not isinstance(values, _lt_python_list) or len(values) != 1
                        or not isinstance(values[0], _lt_text_types)):
                    return None
                return values[0]
            except Exception:
                return None

        def _dialogue_current_text(self, widget):
            current = self._ui_current_text(widget)
            if isinstance(current, _lt_text_types):
                return current
            for name in ("value", "_text"):
                try:
                    value = getattr(widget, name, None)
                    if isinstance(value, _lt_text_types):
                        return value
                except Exception:
                    pass
            try:
                values = getattr(widget, "values", None)
                if (isinstance(values, _lt_python_list) and values
                        and isinstance(values[-1], _lt_text_types)):
                    return values[-1]
            except Exception:
                pass
            return None

        @staticmethod
        def _ui_current_parameter(widget):
            try:
                values = getattr(widget, "text_parameter", None)
                if (not isinstance(values, _lt_python_list) or len(values) != 1
                        or not isinstance(values[0], _lt_text_types)):
                    return None
                return values[0]
            except Exception:
                return None

        def _is_ui_translation_output(self, text):
            try:
                canonical = self._canonical_key_text(text)
                if canonical in self.ui_translation_outputs:
                    return True
                if (re.sub(r"\{[^{}\r\n]*\}", "", canonical).strip()
                        in self.ui_translation_outputs):
                    return True
                match = re.match(
                    r"^\{font=[^{}]+\}(.*)\{/font\}$", canonical,
                    re.I | re.S)
                return (match is not None
                        and self._canonical_key_text(match.group(1))
                            in self.ui_translation_outputs)
            except Exception:
                return False

        def _ui_snapshot(self, widget):
            try:
                if (widget is None or getattr(widget, "tokenized", False)
                        or getattr(widget, "mask", None) is not None):
                    return None
                behavior = getattr(getattr(renpy, "display", None), "behavior", None)
                input_type = getattr(behavior, "Input", None)
                if input_type is not None and isinstance(widget, input_type):
                    return None
                if widget.__class__.__name__ == "Input":
                    return None
                return self._ui_current_text(widget)
            except Exception:
                return None

        def _ui_source_hint(self, widget):
            """Return the Screen Language source file retained by Ren'Py."""
            try:
                location = getattr(widget, "_location", None)
                if (not isinstance(location, (_lt_python_tuple, _lt_python_list))
                        or len(location) < 2
                        or not isinstance(location[0], _lt_text_types)):
                    return None
                filename = location[0].strip().replace("\\", "/")
                if (not filename or "\x00" in filename
                        or "\t" in filename or "\r" in filename
                        or "\n" in filename
                        or re.search(r"\.rpyc?$", filename, re.I) is None):
                    return None
                lowered = filename.lower()
                marker = lowered.rfind("/game/")
                if marker >= 0:
                    filename = filename[marker + 1:]
                elif not lowered.startswith("game/") and ":" in filename:
                    filename = filename.rsplit("/", 1)[-1]
                line = location[1]
                if (not isinstance(line, _lt_int) or isinstance(line, _lt_bool)
                        or line <= 0):
                    return self._bounded_path(filename)
                return self._bounded_path(
                    filename + ":" + _lt_builtins.str(line))
            except Exception:
                return None

        @staticmethod
        def _ui_source_file(source):
            try:
                if (not isinstance(source, _lt_text_types)
                        or len(source) > 512 or "\x00" in source
                        or "\t" in source or "\r" in source or "\n" in source):
                    return None
                match = re.match(r"^(.*\.rpyc?)(?::[1-9][0-9]*)?$", source, re.I)
                return match.group(1) if match is not None else None
            except Exception:
                return None

        @staticmethod
        def _ui_logical_source(text):
            # Typewriter screens in this game keep the untyped suffix inside
            # {alpha=0}...{/alpha}. Translate the complete sentence, not every
            # changing prefix. A fully hidden value is not a typewriter frame
            # yet and must remain hidden.
            try:
                pattern = re.compile(
                    r"^(.*?)\{alpha=0(?:\.0+)?\}(.*?)\{/alpha\}$", re.I | re.S)
                match = pattern.match(text)
                if match is None:
                    return text
                visible = re.sub(r"\{[^{}\r\n]*\}", "", match.group(1))
                if not visible.strip():
                    return None
                return match.group(1) + match.group(2)
            except Exception:
                return text

        @staticmethod
        def _is_parse_report(text):
            if not isinstance(text, _lt_text_types) or "^" not in text or "\n" not in text:
                return False
            return re.match(
                r'\A[ \t]*File[ \t]+"[^"\r\n]+\.rpym?c?"[ \t]*,[ \t]*line[ \t]+'
                r'(?:[0-9]+|\{[0-9]+\}):[^\r\n]+\r?\n[^\r\n]+\r?\n[ \t]*\^+[ \t]*\Z',
                text.strip(), re.I) is not None

        @classmethod
        def _is_diagnostic_text(cls, text):
            if not isinstance(text, _lt_text_types) or not text:
                return False
            if cls._is_parse_report(text):
                return True
            lowered = text.lower()
            traceback = ("traceback (most recent call last):" in lowered
                         or "-- full traceback" in lowered)
            if ("i'm sorry, but an uncaught exception occurred." in lowered
                    and "while running game code" in lowered):
                return True
            exception = re.search(
                r"(?:^|\n)\s*(?:\{[^}\r\n]*\})?(?:[A-Za-z_]\w*\.)*"
                r"(?:[A-Za-z_]\w*(?:Error|Exception)|Exception|Error):", text) is not None
            if traceback and exception:
                return True
            # Keep this structured-report rule aligned with DiagnosticTextPolicy.
            # Neither an 'error' story word nor a filename alone is sufficient.
            frame = re.search(
                r'\bFile\s+"[^"\r\n]+\.(?:rpyc?|py)"\s*,\s*line\s+(?:\d+|\{\d+\})',
                text, re.I) is not None
            return frame and (traceback or exception or ", in script" in lowered)

        def _eligible_ui_text(self, text):
            if (not isinstance(text, _lt_text_types) or not text
                    or len(text) > 50000 or "\x00" in text
                    or self._is_diagnostic_text(text) or self._ui_time_format(text)):
                return False
            plain = re.sub(r"\{[^{}\r\n]*\}", "", text).strip()
            # Interpolation/control markers are not language evidence. Keep
            # the original value intact for the existing protected-text path.
            plain = re.sub(r"__RPT[A-Za-z0-9_]*__", "", plain)
            plain = re.sub(r"\[[A-Za-z_][A-Za-z0-9_.]*(?:![a-z]+)?\]", "", plain).strip()
            source_code = self.source_language.lower().replace("_", "-")
            target_code = self.target_language.lower().replace("_", "-")
            source = source_code.split("-", 1)[0]
            target = target_code.split("-", 1)[0]
            if not plain or source_code == target_code or self._is_ui_translation_output(text):
                return False
            if (target == "zh" and source != "zh"
                    and self._native_text_matches_target(text, require_hint=True)):
                return False
            latin = re.search(u"[A-Za-z\u00c0-\u024f]", plain) is not None
            cyrillic = re.search(u"[\u0400-\u052f]", plain) is not None
            cjk = re.search(u"[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]", plain) is not None
            if source == "en":
                # The selected source language is the preferred layer, not a
                # guarantee that every visible label uses the same script.
                language_match = (latin or cyrillic and target != "ru") and not cjk
            elif source == "ru":
                language_match = cyrillic or latin and not cjk
            elif source == "ja":
                language_match = (re.search(u"[\u3040-\u30ff\u3400-\u9fff]", plain) is not None
                                  or latin and not cjk)
            else:
                language_match = any(character.isalpha() for character in plain)
            if not language_match:
                return False
            lowered = plain.lower()
            if (lowered.startswith(("http://", "https://", "file://", "www."))
                    or re.match(r"^[A-Za-z]:[\\/]", plain)
                    or re.match(r"^@[A-Za-z0-9_.-]{1,64}$", plain)
                    or re.match(r"^[0-9][0-9.,]*\s*[KMB]?$", plain, re.I)
                    or re.match(r"^[0-9a-f]{32,}$", plain, re.I)
                    or re.match(
                        r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-"
                        r"[0-9a-f]{4}-[0-9a-f]{12}$", plain, re.I)):
                return False
            if (not re.search(r"\s", plain)
                    and re.search(
                        r"\.(?:png|jpe?g|webp|gif|mp[34]|ogg|wav|ttf|otf|rpyc?|rpa)$",
                        plain, re.I)):
                return False
            if (not re.search(r"\s", plain)
                    and (re.match(r"^[A-Za-z0-9]+(?:_[A-Za-z0-9]+)+$", plain)
                         or re.match(
                             r"^[A-Za-z_][A-Za-z0-9_]*"
                             r"(?:\.[A-Za-z_][A-Za-z0-9_]*){2,}$", plain))):
                return False
            return True

        @staticmethod
        def _ui_tag_signature(text):
            try:
                result = []
                index = 0
                while index < len(text):
                    character = text[index]
                    if character == "{" and index + 1 < len(text) and text[index + 1] == "{":
                        index += 2
                        continue
                    if character == "}":
                        if index + 1 < len(text) and text[index + 1] == "}":
                            index += 2
                            continue
                        return None
                    if character != "{":
                        index += 1
                        continue
                    end = text.find("}", index + 1)
                    if end < 0 or "{" in text[index + 1:end] or end == index + 1:
                        return None
                    result.append(text[index:end + 1])
                    index = end + 1
                return result
            except Exception:
                return None

        @staticmethod
        def _ui_restore_spacing(source, translation):
            leading = source[:len(source) - len(source.lstrip())]
            trailing = source[len(source.rstrip()):]
            return leading + translation.strip() + trailing

        def _ui_display(self, source, translation, current=None):
            source_tags = self._ui_tag_signature(source)
            translation_tags = self._ui_tag_signature(translation)
            if (not isinstance(translation, _lt_text_types) or not translation
                    or source_tags is None or translation_tags is None
                    or source_tags != translation_tags):
                return None
            # Do not reveal an intentionally transparent value or jump a
            # typewriter ahead. The final, tag-free frame is translated.
            if (isinstance(current, _lt_text_types)
                    and re.search(r"\{alpha=0(?:\.0+)?\}", current, re.I)):
                return None
            return self._display_text(self._ui_restore_spacing(source, translation))

        def _invalidate_ui_binding(self, widget):
            if self.ui_apply_depth:
                return
            try:
                widget_id = id(widget)
                self._ui_generation(widget, True)
                self.ui_bindings.pop(widget_id, None)
                self.ui_skipped_generations.pop(widget_id, None)
            except Exception:
                pass

        def _drop_ui_widget(self, widget_id, reference):
            try:
                current = self.ui_generations.get(widget_id)
                if current is not None and current.get("ref") is reference:
                    self.ui_generations.pop(widget_id, None)
                    self.ui_bindings.pop(widget_id, None)
                    self.ui_skipped_generations.pop(widget_id, None)
            except Exception:
                pass

        def _ui_generation(self, widget, advance=False):
            widget_id = id(widget)
            current = self.ui_generations.get(widget_id)
            if current is not None and current.get("ref")() is widget:
                if advance:
                    current["generation"] += 1
                return current["generation"]
            bridge = self
            reference = weakref.ref(
                widget,
                lambda dead, key=widget_id: bridge._drop_ui_widget(key, dead))
            generation = 1 if advance else 0
            self.ui_generations[widget_id] = {
                "ref": reference,
                "generation": generation,
            }
            return generation

        def _register_ui_binding(self, widget, generation, source, expected):
            self._report_native_language_state()
            widget_id = id(widget)
            try:
                self._ui_generation(widget, False)
                reference = self.ui_generations[widget_id]["ref"]
            except Exception:
                return None
            if len(self.ui_bindings) >= self.ui_binding_limit:
                for key, current in list(self.ui_bindings.items()):
                    if current.get("ref")() is None:
                        self.ui_bindings.pop(key, None)
                if len(self.ui_bindings) >= self.ui_binding_limit:
                    self.ui_skipped_generations[widget_id] = generation
                    return None
            binding = {
                "kind": "ui",
                "ref": reference,
                "generation": generation,
                "source": source,
                "context": self._native_context(),
                "language_revision": self.language_revision,
                "expected": expected,
                "translation": None,
                "checked_state": self.cache_state,
                "last_seen_at": self._clock(),
                "next_capture_at": self._clock() + self.capture_heartbeat_interval,
            }
            self.ui_bindings[widget_id] = binding
            return binding

        @staticmethod
        def _ui_predicting():
            try:
                predicting = getattr(renpy, "predicting", None)
                if callable(predicting):
                    return _lt_bool(predicting())
                predict_module = getattr(
                    getattr(getattr(renpy, "display", None), "predict", None),
                    "predicting", False)
                return _lt_bool(predict_module)
            except Exception:
                return False

        @staticmethod
        def _choice_action_matches(action, expected):
            return expected is not None and (action is expected or (
                isinstance(action, (_lt_python_list, tuple)) and any(item is expected for item in action)))

        def _screen_menu_binding_active(self, binding):
            scope = binding.get("called_screen")
            if scope is not None:
                button = binding["button_ref"]()
                widget = binding["ref"]()
                screen = binding["screen_ref"]()
                return (self.called_choice_screen is scope and button is not None
                        and widget is not None and self._called_screen_displayable(scope) is screen
                        and screen is not None and getattr(button, "_main", None) is widget
                        and getattr(button, "action", None) is binding["button_action"])
            metadata = binding.get("menu_metadata")
            if not isinstance(metadata, _lt_python_dict) or self._ambiguous_menu_source(metadata):
                return False
            if "button_ref" in binding:
                button = binding["button_ref"]()
                if (button is None or getattr(button, "_main", None) is not binding["ref"]()
                        or not self._choice_action_matches(getattr(button, "action", None), metadata.get("action"))):
                    return False
            entry = metadata.get("entry")
            items = metadata.get("items")
            position = metadata.get("position", -1)
            return (self.menu_sources.get(id(entry)) is metadata
                    and isinstance(items, (_lt_python_list, tuple))
                    and 0 <= position < len(items) and items[position] is entry
                    and self._visible_menu_caption(entry) == metadata.get("visible_caption")
                    and self._menu_entry_action(entry)[1] is metadata.get("action"))

        def _observe_screen_menu_widget(self, widget):
            if not self.menu_sources:
                return False
            actual = self._ui_snapshot(widget)
            if actual is None:
                return False
            generation = self._ui_generation(widget, False)
            binding = self.ui_bindings.get(id(widget))
            button = getattr(self, "_rendering_choice_button", None)
            if button is not None and getattr(button, "_main", None) is not widget:
                button = None
            action = getattr(button, "action", None)
            if (binding is not None and binding.get("kind") == "menu"
                    and binding.get("generation") == generation
                    and binding.get("expected") == actual
                    and self._screen_menu_binding_active(binding)):
                binding["last_seen_at"] = self._clock()
            else:
                parameter = self._ui_current_parameter(widget)
                candidates = []
                reserved = False
                decorations = {}
                for metadata in self.menu_sources.values():
                    caption = metadata.get("visible_caption")
                    if not isinstance(caption, _lt_text_types):
                        continue
                    owns_action = self._choice_action_matches(action, metadata.get("action"))
                    # Ren'Py can render the HUD before the first choice button.
                    # Use screen identity only when both displayables are known.
                    scope = metadata.get("menu_scope")
                    if not owns_action and scope is not None and (parameter == caption or actual == caption):
                        owner = self._called_screen_displayable(scope)
                        if owner is not None:
                            try:
                                current = renpy.display.screen.current_screen()
                            except Exception:
                                current = None
                            if current is not None and current is not owner:
                                continue
                    if owns_action and actual != caption:
                        extra = self._menu_caption_layers(actual).get(self._expand_translation(caption))
                        if extra is not None:
                            body, before, after = metadata.get("menu_decoration") or (caption, "", "")
                            decorations[id(metadata)] = body, extra[0] + before, after + extra[1]
                    if (parameter != caption and actual != self._expand_translation(caption)
                            and id(metadata) not in decorations):
                        if parameter == metadata.get("source") or actual == metadata.get("source"):
                            reserved = True
                        continue
                    # A raw menu may have no matching screen widget. Keep
                    # its caption out of the UI cache, including during a
                    # redraw after its action or screen has been replaced.
                    reserved = True
                    if not metadata.get("screen_caption"):
                        continue
                    if self._ambiguous_menu_source(metadata):
                        return True
                    candidate = {"menu_metadata": metadata}
                    if self._screen_menu_binding_active(candidate):
                        candidates.append(metadata)
                # Duplicate captions with different contextual meanings are
                # ambiguous; do not guess which action a rendered widget owns.
                if not candidates:
                    if reserved and self.menu_depth:
                        try:
                            return not getattr(renpy.context(), "_menu", False)
                        except Exception:
                            return True
                    return False
                # Prefer a real Button -> Text -> action association. An
                # unrelated button can carry the same caption as a choice.
                matched = [m for m in candidates if self._choice_action_matches(action, m.get("action"))]
                if matched:
                    candidates = matched
                elif action is not None and self._cached_ui(actual) is not None:
                    return False
                identities = _lt_python_set((m["source"], m.get("context")) for m in candidates)
                if len(identities) != 1:
                    return True
                metadata = candidates[0]
                if not matched and self.directory_mode:
                    # A retained HUD label and a second ordinary Text on the
                    # same screen should not steal a live choice's binding.
                    if (binding is not None and binding.get("kind") == "ui"
                            and binding.get("generation") == generation and binding.get("expected") == actual):
                        return False
                    owner = metadata.get("widget_ref")
                    other = owner() if owner is not None else None
                    if (other is not None and other is not widget
                            and self.ui_bindings.get(id(other), {}).get("menu_metadata") is metadata
                            and self._cached_ui(actual) is not None):
                        return False
                binding = self._register_ui_binding(widget, generation, metadata["source"], actual)
                if binding is None:
                    return True
                metadata["widget_ref"] = binding["ref"]
                if matched:
                    try:
                        binding["button_ref"] = weakref.ref(button)
                    except TypeError:
                        pass
                binding.update(kind="menu", context=metadata.get("context"),
                               node_id=metadata.get("node_id"), menu_metadata=metadata,
                               menu_decoration=decorations.get(id(metadata), metadata.get("menu_decoration")),
                               stable_since=self._clock(), requested=False)
                if not metadata.get("screen_captured"):
                    metadata["screen_captured"] = True
                    self._record_runtime_progress("menu", metadata["source"],
                                                  metadata.get("context"),
                                                  metadata.get("node_id") or "renpy-visible-menu")
                    node = self._current_ast_node() if self.directory_mode else None
                    capture_id = self._report_capture(
                        "menu", metadata["source"], metadata.get("context"), None, None,
                        metadata.get("node_id"), metadata.get("branch_path"),
                        route_anchor=node is not None)
                    if node is not None:
                        self._report_route_prediction(node, capture_id, "menu", metadata["source"],
                                                      metadata.get("context"), metadata.get("node_id"))
            cached = self._cached("menu", binding["source"], binding.get("context"))
            if cached is not None:
                if cached != binding.get("translation"):
                    self._apply_ui_binding(binding, cached)
            return True

        def _speaker_style_alias(self, source):
            if (not isinstance(source, _lt_text_types) or not source or len(source) > 512
                    or "[" in source or "]" in source):
                return None
            # Inspect only the final text of the widget. Never resolve a GUI
            # expression or load a font to infer what the game might display.
            if source.startswith("{glitch="):
                expanded = re.match(
                    r"^(\{glitch=[0-9]{1,2}(?:\.[0-9]{1,3})?\}"
                    r"\{color=#(?:[a-fA-F0-9]{6}|[a-fA-F0-9]{8})\}"
                    r"\{font=(?:[A-Za-z_0-9 -]+/){0,8}[A-Za-z_0-9 -]+\.(?:[TtOo][Tt][Ff])\}"
                    r"\{size=[1-9][0-9]{0,2}\})([^{}\r\n]+)(\{/glitch\})\Z", source)
                if expanded and self._simple_speaker_spelling(expanded.group(2)):
                    return expanded.group(2), expanded.group(1), expanded.group(3)
                return None
            # A few labels end italics immediately before the final parenthesis.
            # Keep the pair in the plain lookup and remember the original end.
            if source.startswith("{i}") and source.endswith("{/i})"):
                first, sep, note = source[3:-5].partition("(")
                if sep and self._simple_speaker_spelling(first) and self._simple_speaker_spelling(note):
                    return first + sep + note + ")", "{i}", "{/i})"
                return None
            # Some say screens begin the entire label with a single color
            # change and omit the close tag. Keep spacing and the full display
            # label, including joined speakers. Never infer individual names.
            opening = re.match(r"^[ \t]*\{color=#[a-fA-F0-9]{6}\}[ \t]*", source)
            if opening:
                plain = source[opening.end():].rstrip(" \t")
                if (0 < len(plain) <= 96 and any(c.isalpha() for c in plain)
                        and all(c.isalnum() or c in u" \t.-'\u2019\u00b7+/" for c in plain)):
                    end = opening.end() + len(plain)
                    return plain, source[:opening.end()], source[end:]
            wrapped = self._ui_outer_style_alias(source) if source.startswith("{") else None
            body, before, after = wrapped or (source, "", "")
            # An inline icon at the end of a real speaker label is decoration.
            # Only preserve a static identifier or a simple relative image path.
            icon = re.search(
                r"[ \t]*\{image=(?:[A-Za-z_][A-Za-z_0-9]{0,63}|"
                r"(?:[A-Za-z_0-9-]+/){0,8}[A-Za-z_0-9-]+\.(?:png|jpe?g|webp))\}[ \t]*\Z",
                body)
            if not icon:
                return wrapped
            label = body[:icon.start()]
            suffix = body[icon.start():] + after
            if label.startswith("{"):
                inner = self._ui_outer_style_alias(label)
                if inner is None:
                    return None
                label, prefix, closing = inner
                before += prefix
                suffix = closing + suffix
            if not label.strip() or any(c in label for c in u"{}%\r\n\\"):
                return None
            return label, before, suffix

        def _speaker_label(self, widget, source):
            # Roles are supplied by the actual say screen, not guessed from
            # capitalization. Never evaluate a character expression.
            if (not source or len(source) > 96 or self._system_menu_active()
                    or self.menu_depth or not self.current_dialogue
                    or any(ch in source for ch in "\n\r[]{}")):
                return False
            try:
                if renpy.get_widget("say", "who") is widget:
                    return True
            except Exception:
                pass
            speaker = self.current_dialogue.get("speaker_display")
            if not isinstance(speaker, _lt_text_types) or not speaker.strip():
                return False
            if "{" in speaker:
                alias = self._speaker_style_alias(speaker)
                if alias is not None:
                    speaker = alias[0]
            if speaker.strip().lower() != source.strip().lower():
                return False
            try:
                if renpy.get_screen("history") is not None:
                    return False
            except Exception:
                pass
            return self.current_dialogue.get("source") != source

        def _colored_say_label(self, widget, source):
            # Inline color runs belong to a *single* declared name. Do not
            # infer a name from a custom screen or an adjacent UI label.
            if (widget is None or not self.current_dialogue or self.menu_depth
                    or self._system_menu_active() or len(source) > 96):
                return False
            try:
                if renpy.get_widget("say", "who") is not widget:
                    return False
            except Exception:
                return False
            plain, runs = re.subn(
                r"\{color=#?(?:[a-fA-F0-9]{3,4}|[a-fA-F0-9]{6}|[a-fA-F0-9]{8})\}([^{}]+)\{/color\}",
                r"\1", source)
            return (runs >= 1 and any(c.isalpha() for c in plain)
                    and all(c.isalpha() or c in u" &+'\u2019.,-" for c in plain))

        def _has_inline_speaker_color(self, source):
            return ("{color=" in source and
                    (source.count("{color=") > 1 or self._speaker_style_alias(source) is None))

        def _speaker_source(self, widget, source):
            # The say screen can wrap the declared display name in a color,
            # font or emphasis tag. Never strip substitutions, timing, links
            # or inline tags, or let a UI translation supply a speaker.
            if (not self.current_dialogue or not isinstance(source, _lt_text_types)
                    or not source or len(source) > 512 or "[" in source or "]" in source):
                return None
            if self._has_inline_speaker_color(source):
                return (source, "", "") if self._colored_say_label(widget, source) else None
            alias = self._speaker_style_alias(source) if "{" in source else None
            plain, prefix, suffix = alias or (source, "", "")
            if not self._speaker_label(widget, plain):
                return None
            if suffix.strip():
                # Keep exact, valid styled entries ahead of an unstyled alias.
                exact = self._cached("name", source)
                if exact and self._ui_tag_signature(source) == self._ui_tag_signature(exact):
                    return source, "", ""
            return plain, prefix, suffix

        def _cached_history_dialogue(self, source):
            # A history widget is neither a new UI string nor the current
            # playhead. Require a real dialogue key, never a wildcard match.
            text = self._canonical_key_text(source)
            if (not text or ("dialogue\x1f" + text not in self.cache_by_text
                             and ("dialogue", text) not in getattr(self, "_base_captions", {})
                             and self._cache_key("dialogue", source) not in self.cache)):
                return None
            try:
                if (renpy.get_screen("history") is not None and not self._system_menu_active()
                        and any(getattr(row, "what", None) == source
                                for row in getattr(renpy.store, "_history_list", ()))
                        and self._cached_ui(source) is None):
                    return self._cached("dialogue", source)
            except Exception:
                pass
            return None

        def _observe_ui_widget(self, widget):
            if (getattr(widget, "_en_cn_dlss5_notice", False)
                    or not self._native_language_active() or self.ui_apply_depth
                    or self.ui_capture_depth
                    or self._ui_predicting()):
                return
            current_dialogue = self.current_dialogue
            if current_dialogue is not None:
                try:
                    if self._resolve_widget(current_dialogue) is widget:
                        return
                except Exception:
                    pass
            if self._observe_screen_menu_widget(widget):
                return
            choice = self.ui_bindings.get(id(widget))
            if choice is not None and choice.get("called_screen") is not None:
                if self._screen_menu_binding_active(choice):
                    return
            if not self.directory_mode:
                return
            # A story choice spans the whole interaction. The HUD is still
            # visible and Ren'Py may have just rebuilt its Text widgets.
            # Only actual choice captions belong to the menu handling above.
            actual = self._ui_snapshot(widget)
            if actual is None:
                return
            # Source discovery is independent from text discovery. Report the
            # file before cache/translation/English filters so an already
            # translated first widget still focuses the complete source file.
            source_hint = self._ui_source_hint(widget)
            self._record_runtime_source(source_hint)
            if re.match(
                    r"^\s*\d{1,2}:\d{2}\s*(?:AM|PM)\s*"
                    r"\{alpha=0(?:\.0+)?\}\d+\{/alpha\}\s*$",
                    actual, re.I):
                return
            try:
                generation = self._ui_generation(widget, False)
            except Exception:
                return
            if self.ui_skipped_generations.get(id(widget)) == generation:
                return
            existing = self.ui_bindings.get(id(widget))
            if (existing is not None
                    and existing.get("generation") == generation
                    and existing.get("expected") == actual
                    and existing.get("checked_state") == self.cache_state):
                existing["last_seen_at"] = self._clock()
                return
            if existing is not None:
                self.ui_bindings.pop(id(widget), None)
            parameter = self._ui_current_parameter(widget)
            parameter_source = (
                self._source_layer_visible_text(self._ui_logical_source(parameter))
                if isinstance(parameter, _lt_text_types) else None)
            actual_source = self._source_layer_visible_text(self._ui_logical_source(actual))
            eligible_actual = self._eligible_ui_text(actual_source)
            progress_source = actual_source if eligible_actual else parameter_source
            speaker = self._speaker_source(widget, actual_source) if eligible_actual else None
            if speaker is not None:
                label, prefix, suffix = speaker
                binding = self._register_ui_binding(widget, generation, label, actual)
                if binding is None:
                    return
                binding["kind"] = "name"
                if prefix or suffix:
                    binding["speaker_style"] = prefix, suffix
                location = source_hint or "renpy-speaker"
                self._record_runtime_progress("name", label, None, location)
                self._report_capture("name", label, None, None, None, location, "current-screen")
                cached = self._cached("name", label)
                if cached is not None:
                    self._apply_ui_binding(binding, cached)
                else:
                    self._request("name", label, None, None, None, location, "current-screen", "live")
                return
            if eligible_actual:
                history = self._cached_history_dialogue(actual_source)
                if history is not None:
                    binding = self._register_ui_binding(widget, generation, actual_source, actual)
                    if binding is not None:
                        binding["kind"] = "dialogue"
                        self._apply_ui_binding(binding, history)
                    return
            if eligible_actual or self._eligible_ui_text(progress_source):
                self._record_ui_progress_once(
                    widget, generation, progress_source, None,
                    source_hint or "renpy-visible-text")
            parameter_cached = (
                self._cached_ui(parameter_source, self._system_menu_active())
                if parameter_source is not None else None)
            if (parameter_cached is not None and parameter_source != actual
                    and self._ui_display(parameter_source, parameter_cached, actual) == actual):
                binding = self._register_ui_binding(
                    widget, generation, parameter_source, actual)
                if binding is not None:
                    binding["translation"] = parameter_cached
                return
            if self._is_ui_translation_output(actual):
                return
            source = actual_source
            if not eligible_actual:
                return
            binding = self._register_ui_binding(widget, generation, source, actual)
            if binding is None:
                return
            binding["system_menu"] = self._system_menu_active()
            cached = self._cached_ui(source, binding["system_menu"])
            if cached is not None:
                self._apply_ui_binding(binding, cached)
                return
            key = self._canonical_key_text(source)
            if (key not in self.ui_reported_keys
                    and len(self.ui_reported_keys) < self.runtime_miss_limit):
                self.ui_reported_keys.add(key)
            self._request(
                "ui", source, None, None, None,
                source_hint or "renpy-visible-text", "current-screen", "live")

        def _apply_ui_binding(self, binding, translation, acknowledge=True):
            if not self._native_language_active():
                return False
            if binding.get("language_revision", self.language_revision) != self.language_revision:
                return False
            reference = binding.get("ref")
            widget = reference() if callable(reference) else None
            source = binding.get("source")
            menu_binding = binding.get("kind") == "menu"
            if (binding.get("kind") == "name" and source and self._has_inline_speaker_color(source)
                    and (not self._colored_say_label(widget, source)
                         or not isinstance(translation, _lt_text_types)
                         or any(c in translation for c in "[]%\r\n\\"))):
                return False
            if menu_binding:
                if not self._screen_menu_binding_active(binding):
                    return False
                display = self._menu_translation(source, translation,
                                                 binding["expected"] if binding.get("called_screen") is not None
                                                 else binding["menu_metadata"].get("visible_caption"),
                                                 expand=binding.get("called_screen") is None,
                                                 decoration=binding.get("menu_decoration"))
            else:
                display = self._ui_display(source, translation, binding.get("expected"))
                if display is not None and binding.get("speaker_style"):
                    prefix, suffix = binding["speaker_style"]
                    if suffix == "{/i})":
                        # The translated pair can use full-width punctuation or
                        # be absent altogether. Never invent a closing mark.
                        suffix = "{/i}"
                        if re.match(u"^[^()（）]+(?:\\([^()（）]+\\)|（[^()（）]+）)\\Z", display):
                            display = display[:-1] + suffix + display[-1:]
                            suffix = ""
                    display = prefix + display + suffix
            if widget is None or display is None or self.ui_text_original_set_text is None:
                return False
            try:
                generation = self._ui_generation(widget, False)
            except Exception:
                return False
            if (generation != binding.get("generation")
                    or self._ui_current_text(widget) != binding.get("expected")):
                return False
            saved = {}
            for name in ("text_parameter", "substitute", "_uses_scope"):
                try:
                    saved[name] = (True, getattr(widget, name))
                except Exception:
                    saved[name] = (False, None)
            self.ui_apply_depth += 1
            try:
                changed = self.ui_text_original_set_text(
                    widget, display, None, False, True)
            except Exception:
                changed = False
            finally:
                self.ui_apply_depth = max(0, self.ui_apply_depth - 1)
                for name, item in saved.items():
                    try:
                        if item[0]:
                            setattr(widget, name, item[1])
                        elif hasattr(widget, name):
                            delattr(widget, name)
                    except Exception:
                        pass
            if ((changed is False and not menu_binding)
                    or self._ui_current_text(widget) != display):
                return False
            binding["expected"] = display
            binding["translation"] = translation
            binding["checked_state"] = self.cache_state
            self._apply_font(widget)
            try:
                redraw = getattr(renpy, "redraw", None)
                if callable(redraw):
                    redraw(widget, 0)
            except Exception:
                pass
            if acknowledge:
                self._report_translation_applied(
                    "cache", "menu" if menu_binding else binding.get("kind", "ui"), source,
                    binding.get("context") if menu_binding else None,
                    "applied", 1, 1, 0, "cache")
            return True

        def _apply_ui_cache_reload(self):
            if len(self.ui_bindings) < self.ui_binding_limit:
                self.ui_skipped_generations.clear()
            for widget_id, binding in list(self.ui_bindings.items()):
                try:
                    reference = binding.get("ref")
                    if reference() is None:
                        self.ui_bindings.pop(widget_id, None)
                        continue
                    cached = (self._cached(binding["kind"], binding.get("source"), binding.get("context"))
                              if binding.get("kind") in ("menu", "name", "dialogue") else self._cached_ui(binding.get("source"), binding.get("system_menu", False)))
                    binding["checked_state"] = self.cache_state
                    if cached is not None and cached != binding.get("translation"):
                        if not self._apply_ui_binding(binding, cached):
                            if binding.get("kind") == "menu" and self._screen_menu_binding_active(binding):
                                binding["retry_not_before"] = self._clock() + self.failed_retry_delay
                            else:
                                self.ui_bindings.pop(widget_id, None)
                except Exception:
                    pass

        def _make_text_set_text_wrapper(self, original):
            bridge = self
            self.ui_text_original_set_text = original

            @functools.wraps(original)
            def wrapped_set_text(widget, text, *args, **kwargs):
                result = original(widget, text, *args, **kwargs)
                update = kwargs.get("update", args[2] if len(args) >= 3 else True)
                # False means the substituted pixels are unchanged, not that
                # their source/scope is unchanged. Ren'Py has already updated
                # text_parameter before returning False; a reused Screen Text
                # may now own native text equal to our last translation.
                if (update and not bridge.ui_apply_depth
                        and not getattr(widget, "locked", False)):
                    bridge._invalidate_ui_binding(widget)
                return result

            wrapped_set_text._en_cn_live_translator_text_set = True
            return wrapped_set_text

        def _make_text_render_wrapper(self, original):
            bridge = self

            @functools.wraps(original)
            def wrapped_render(widget, *args, **kwargs):
                try:
                    bridge._observe_ui_widget(widget)
                except Exception:
                    pass
                return original(widget, *args, **kwargs)

            wrapped_render._en_cn_live_translator_text_render = True
            return wrapped_render

        def _display_translation(self, text):
            return self._display_text(self._expand_translation(text))

        def _display_text(self, text):
            # The native glyph resolver must see the original style/tag font to
            # keep game-owned PUA icons. A global {font=...} tag loses that source.
            return text

        def _font_diagnostic(self, detail):
            reported = getattr(self, "_font_reported", None)
            if reported is None:
                reported = self._font_reported = set()
            if detail in reported or len(reported) >= 32:
                return
            reported.add(detail)
            try:
                self.outbound.put({"type": "bridge_status", "id": "renpy-font",
                                   "kind": "status", "text": detail})
            except Exception:
                pass

        def _font_provider(self):
            store = getattr(globals().get("renpy"), "store", None)
            # An exported language may already own the TextSegment hook.
            for key in ("_lt_native_languages", "_lt_live_fonts"):
                provider = getattr(store, key, None)
                if all(callable(getattr(provider, name, None)) for name in
                       ("native_font_enabled", "language_font", "prepare_font_inventory", "install_font_resolver")):
                    return provider
            return None

        def _register_live_font_bridge(self):
            # The bridge lives in a hide block. Keep its weak reference on the
            # runtime resolver function, never in the game's save/store data.
            try:
                native = self._font_provider()
                if native is None:
                    # Some games register the resolver in a later init block.
                    store = getattr(globals().get("renpy"), "store", None)
                    lazy = getattr(getattr(store, "_lt_native_languages", None), "native_font_enabled", None)
                    if callable(lazy):
                        lazy.live_bridge = weakref.ref(self)
                    return
                enabled = getattr(native, "native_font_enabled", None)
                if callable(enabled):
                    enabled.live_bridge = weakref.ref(self)
                    if not getattr(self, "_live_fonts_ready", False):
                        native.prepare_font_inventory()
                        native.install_font_resolver()
                        self._live_fonts_ready = True
                        self._font_diagnostic("renpy_font_resolver_ready")
            except Exception:
                self._font_diagnostic("renpy_font_resolver_setup_failed")

        def _apply_font(self, widget):
            if not self.font or widget is None or not self._native_language_active():
                return
            try:
                self._register_live_font_bridge()
                native = self._font_provider()
                resolve = getattr(native, "language_font", None)
                prepare = getattr(native, "prepare_font_inventory", None)
                install = getattr(native, "install_font_resolver", None)
                enabled = getattr(native, "native_font_enabled", None)
                if callable(enabled) and not enabled():
                    return
                if not callable(resolve) or not callable(prepare) or not callable(install):
                    # Retain the game font rather than destroy its private icons.
                    self._font_diagnostic("renpy_font_resolver_unavailable_original_preserved")
                    return
                prepare()
                install()
                # TextSegment copies apply NativeFontGroup at the actual glyph
                # boundary. Keep widget.style intact so a reused Text also
                # returns to its original font when the language is switched.
                self._font_diagnostic("renpy_font_segmented_original_pua_preserved")
            except Exception:
                self._font_diagnostic("renpy_font_resolver_failed_original_preserved")

        def _resolve_widget(self, current):
            locator = current.get("locator")
            if isinstance(locator, tuple) and len(locator) >= 3:
                try:
                    getter = getattr(renpy, "get_displayable", None)
                    if callable(getter):
                        widget = getter(locator[0], locator[1], locator[2])
                        if widget is not None:
                            return widget
                except Exception:
                    pass
                try:
                    getter = getattr(renpy.display.screen, "get_widget", None)
                    if callable(getter):
                        widget = getter(locator[0], locator[1], locator[2])
                        if widget is not None:
                            return widget
                except Exception:
                    pass
            return current.get("widget")

        @staticmethod
        def _dialogue_slice_plan(widget, source, display):
            """Map the engine's active pause segment, without advancing it."""
            start = getattr(widget, "start", None)
            end = getattr(widget, "end", None)
            if start is None:
                return display, None, None, None
            if not isinstance(source, _lt_text_types):
                return None
            tag_pattern = r"(\{\{)|(\{(?:p|w|nw|fast|done)(?:=[^}]*)?\})"
            old_tags = [match.group(2) for match in re.finditer(tag_pattern, source)
                        if match.group(2) is not None]
            new_tags = [match.group(2) for match in re.finditer(tag_pattern, display)
                        if match.group(2) is not None]
            if old_tags != new_tags:
                return None
            parser = getattr(getattr(renpy, "character", None), "DialogueTextTags", None)
            if not callable(parser):
                # Ordinary text does not need dialogue tag parsing. A missing
                # internal API must not turn an explicit pause into full text.
                if old_tags or new_tags:
                    return None
                return display, None, None, None
            try:
                old = parser(source)
                new = parser(display)
                old_ranges = list(zip(old.pause_start, old.pause_end))
                new_ranges = list(zip(new.pause_start, new.pause_end))
                if (len(old_ranges) != len(new_ranges)
                        or list(old.pause_delay) != list(new.pause_delay)):
                    return None
                matches = [index for index, pair in enumerate(old_ranges)
                           if pair == (start, end)]
                if len(matches) == 1:
                    index = matches[0]
                    afm_starts = getattr(new, "afm_start", None)
                    afm = afm_starts[index] if afm_starts is not None else None
                    return new.text, new_ranges[index][0], new_ranges[index][1], afm
                # all_at_once deliberately spans every pause. Keep the same
                # native policy instead of introducing new interaction steps.
                if (old_ranges and new_ranges and start == old.pause_start[0]
                        and end == old.pause_end[-1]):
                    afm_starts = getattr(new, "afm_start", None)
                    afm = afm_starts[0] if afm_starts is not None else None
                    return new.text, new.pause_start[0], new.pause_end[-1], afm
            except Exception:
                return None
            return None

        def _apply_dialogue(self, current, translation):
            if not self._native_language_active():
                return False, "disabled"
            if current.get("language_revision", self.language_revision) != self.language_revision:
                return False, "stale_language"
            widget = self._resolve_widget(current)
            set_text = getattr(widget, "set_text", None)
            if not callable(set_text):
                return False, "widget_missing"
            display = self._display_translation(translation)
            expected = current.get("expected_display")
            observed = self._dialogue_current_text(widget)
            if (isinstance(expected, _lt_text_types)
                    and isinstance(observed, _lt_text_types)
                    and observed != expected):
                current["binding_stale"] = True
                return False, "stale"
            slice_plan = self._dialogue_slice_plan(widget, observed, display)
            if slice_plan is None:
                return False, "dialogue_segment_unmatched"
            display, start, end, afm_start = slice_plan
            try:
                changed = set_text(display, substitute=False, update=True)
                if changed is False:
                    return False, "set_text_failed"
                observed = self._dialogue_current_text(widget)
                if isinstance(observed, _lt_text_types) and observed != display:
                    return False, "set_text_failed"
                # A late result may finish the current typewriter segment,
                # but must keep everything after {w}/{p}/{nw=...} hidden.
                widget.start = start
                widget.end = end
                widget.slow = False
                if afm_start is not None and hasattr(widget, "afm_start"):
                    widget.afm_start = afm_start
                self._apply_font(widget)
                redraw = getattr(renpy, "redraw", None)
                if callable(redraw):
                    redraw(widget, 0)
                current["expected_display"] = display
                current["translation"] = translation
                current.pop("binding_stale", None)
                return True, "applied"
            except Exception:
                return False, "set_text_failed"

        @staticmethod
        def _widget_from_show_result(show_result):
            if callable(getattr(show_result, "set_text", None)):
                return show_result
            if isinstance(show_result, tuple) and len(show_result) >= 3:
                try:
                    getter = getattr(renpy, "get_displayable", None)
                    if callable(getter):
                        widget = getter(show_result[0], show_result[1], show_result[2])
                        if widget is not None:
                            return widget
                except Exception:
                    pass
                try:
                    getter = getattr(renpy.display.screen, "get_widget", None)
                    if callable(getter):
                        return getter(show_result[0], show_result[1], show_result[2])
                except Exception:
                    pass
            return None

        @staticmethod
        def _native_language_hint(language):
            if not isinstance(language, _lt_text_types):
                return ""
            # PairLanguageName identifies the rendered destination layer before
            # _from_. That suffix is the package's configured input pair, not
            # the language currently displayed by this native TL dictionary.
            managed = re.match(r"\Alive_translator_(schinese|tchinese|japanese)(?:_from_[a-z0-9_]+)?\Z",
                               language.lower())
            if managed is not None:
                return {"schinese": "zh-CN", "tchinese": "zh-TW", "japanese": "ja"}[managed.group(1)]
            normalized = language.lower().replace("_", "-")
            if normalized in ("ja", "ja-jp", "jp", "japanese", "jpn"):
                return "ja"
            if normalized in ("tchinese", "zhtw", "chinese-traditional", "traditional-chinese", "traditionalchinese", "zh-tw",
                              "zh-hant", "zh-hk", "cht", "tradch"):
                return "zh-TW"
            if normalized in ("schinese", "zhcn", "chinese-simplified", "simplified-chinese", "simplifiedchinese", "zh-cn",
                              "zh-hans", "chs", "simpch", "chinese", "zh", "cn", "chinae", "chinacl"):
                return "zh-CN"
            return ""

        def _native_text_matches_target(self, text, require_hint=False):
            if not self._already_chinese(text):
                return False
            target = self.target_language.lower().replace("_", "-")
            if not target.startswith("zh"):
                return False
            preferences = getattr(getattr(globals().get("renpy"), "game", None), "preferences", None)
            language = getattr(preferences, "language", None) if preferences is not None else None
            hint = self._native_language_hint(language)
            if not language and getattr(self, "auto_source", "") == "ja":
                hint = "ja"
            if language and language == getattr(self, "planned_target", None) and self._native_target_layer_active():
                hint = self.target_language
            if hint == "ja":
                # Japanese can contain only Han characters (for example 設定).
                # A reliable native layer name is stronger than script alone.
                return False
            target_traditional = target in ("zh-tw", "zh-hk", "zh-hant")
            if hint == "zh-TW":
                return target_traditional
            if hint == "zh-CN":
                return not target_traditional
            # Unlabelled pure Han is ambiguous. Preserve the previous native
            # dialogue behavior; do not invent a Japanese language identity.
            return self._native_target_layer_active() if require_hint else True

        def _dialogue_plan(self, who, what):
            node = self._current_ast_node()
            if node is not None and node.__class__.__name__ in ("Translate", "TranslateSay"):
                node, unused_reason = self._effective_translation_node(node)
            index_by_identity = {}
            if not self.directory_mode:
                try:
                    unused_nodes, index_by_identity = self._script_index()
                except Exception:
                    pass
            speaker_display = self._speaker_display(who)
            metadata = self._visible_dialogue_entry(
                node, what, speaker_display, index_by_identity)
            cached = self._cached(
                "dialogue", metadata["text"], metadata.get("context"))
            if (self.target_language.lower().startswith("zh")
                    and not self.source_language.lower().startswith("zh")
                    and self._native_text_matches_target(what)):
                # Preserve the actual native display, even if an older machine
                # cache contains a value for the same node/source.
                metadata["text"] = what
                cached = what
            return node, metadata, cached

        @staticmethod
        def _is_standard_adv_show(show_function):
            try:
                character = getattr(renpy, "character", None)
                adv_type = getattr(character, "ADVCharacter", None)
                expected = getattr(adv_type, "do_show", None)
                expected = getattr(
                    expected, "__func__", getattr(expected, "im_func", expected))
                actual = getattr(
                    show_function, "__func__",
                    getattr(show_function, "im_func", show_function))
                owner = getattr(
                    show_function, "__self__",
                    getattr(show_function, "im_self", None))
                return owner is not None and expected is not None and actual is expected
            except Exception:
                return False

        def _make_show_wrapper(self, original_show, dialogue_plan=None,
                               display_prepared=False, defer_cached=False):
            bridge = self

            @functools.wraps(original_show)
            def wrapped_show(who, what, *args, **kwargs):
                if not bridge._native_language_active():
                    return original_show(who, what, *args, **kwargs)
                if not isinstance(what, _lt_text_types) or not what or "\x00" in what:
                    return original_show(who, what, *args, **kwargs)

                plan = dialogue_plan or bridge._dialogue_plan(who, what)
                node, metadata, cached = plan
                raw = metadata["text"]
                context = metadata.get("context")
                speaker_key = metadata.get("speaker_key")
                speaker_display = metadata.get("speaker_display")
                node_id = metadata.get("node_id")
                bridge._record_runtime_progress(
                    "dialogue", raw, context,
                    node_id or context or "renpy-visible-dialogue")
                display_what = (
                    bridge._display_translation(cached)
                    if cached is not None and not display_prepared and not defer_cached
                    else what)
                bridge.ui_capture_depth += 1
                try:
                    result = original_show(who, display_what, *args, **kwargs)
                finally:
                    bridge.ui_capture_depth = max(0, bridge.ui_capture_depth - 1)
                dialogue_widget = bridge._widget_from_show_result(result)
                observed_display = bridge._dialogue_current_text(dialogue_widget)
                cached_applied = cached is not None and not defer_cached
                bridge.current_dialogue = {
                    "id": None,
                    "language_revision": bridge.language_revision,
                    "source": raw,
                    "context": context,
                    "speaker_key": speaker_key,
                    "speaker_display": speaker_display,
                    "node_id": node_id,
                    "branch_path": metadata.get("branch_path"),
                    "widget": dialogue_widget,
                    "locator": result if isinstance(result, tuple) else None,
                    "stable_since": bridge._clock(),
                    # The engine has validated this cached custom/NVL text.
                    # An explicit ready flag avoids floating-point subtraction
                    # delaying its first periodic application by another tick.
                    "deferred_cache_ready": cached is not None and defer_cached,
                    "requested": cached is not None,
                    "retry_not_before": 0.0,
                    "next_capture_at": bridge._clock() + bridge.capture_heartbeat_interval,
                    "translation_applied": cached_applied,
                    "expected_display": (
                        observed_display
                        if isinstance(observed_display, _lt_text_types)
                        else display_what),
                    "translation": cached if cached_applied else None,
                }
                if cached is not None and defer_cached:
                    bridge.current_dialogue["pending_apply_ack"] = {
                        "id": "cache", "kind": "dialogue", "text": raw,
                        "context": context,
                    }
                capture_id = bridge._report_capture(
                    "dialogue", raw, context, speaker_key, speaker_display,
                    node_id, "current", route_anchor=bridge.directory_mode and node is not None)
                bridge._report_route_prediction(
                    node, capture_id, "dialogue", raw, context, node_id or "current")
                if cached_applied:
                    bridge._report_translation_applied(
                        "cache", "dialogue", raw, context,
                        "applied", 1, 1, 0, "cache")
                bridge._start_background_prefetch(node, raw, speaker_display)
                return result

            wrapped_show._en_cn_live_translator_show = True
            return wrapped_show

        def _make_say_wrapper(self, original):
            bridge = self

            @functools.wraps(original)
            def wrapped_say(*args, **kwargs):
                if not bridge._native_language_active():
                    return original(*args, **kwargs)
                show_function = args[2] if len(args) >= 3 else kwargs.get("show_function")
                if not callable(show_function):
                    return original(*args, **kwargs)
                if getattr(show_function, "_en_cn_live_translator_show", False):
                    return original(*args, **kwargs)

                interact = kwargs.get("interact", args[3] if len(args) >= 4 else True)
                node = bridge._current_ast_node()
                config = getattr(renpy, "config", None)
                keep_for_menu = (
                    not interact
                    and node is not None
                    and node.__class__.__name__ == "Menu"
                    and getattr(config, "narrator_menu", False)
                )

                call_args = list(args)
                call_kwargs = dict(kwargs)
                who = args[0] if args else kwargs.get("who")
                source_what = args[1] if len(args) >= 2 else kwargs.get("what")
                dialogue_plan = None
                display_prepared = False
                defer_cached = False
                if (isinstance(source_what, _lt_text_types)
                        and source_what and "\x00" not in source_what):
                    dialogue_plan = bridge._dialogue_plan(who, source_what)
                    cached = dialogue_plan[2]
                    if (cached is not None
                            and bridge._is_standard_adv_show(show_function)):
                        display = bridge._display_translation(cached)
                        dtt_index = 19
                        if len(call_args) >= 2:
                            call_args[1] = display
                        else:
                            call_kwargs["what"] = display
                        # Character.__call__ built dtt from the source before
                        # reaching display_say. Clear it so the target engine
                        # rebuilds pause/start/end data from the translated
                        # value and keeps its internal what string identical to
                        # the Text returned by the standard ADV say screen.
                        if len(call_args) > dtt_index:
                            call_args[dtt_index] = None
                        elif "dtt" in call_kwargs:
                            call_kwargs["dtt"] = None
                        display_prepared = True
                    elif cached is not None:
                        # NVL and custom show functions may render from their
                        # own retained source instead of the passed argument.
                        # Let the engine validate the source first, then apply
                        # the cache through the existing periodic Text update.
                        defer_cached = True

                wrapped_show = bridge._make_show_wrapper(
                    show_function, dialogue_plan, display_prepared, defer_cached)
                if len(call_args) >= 3:
                    call_args[2] = wrapped_show
                else:
                    call_kwargs["show_function"] = wrapped_show
                try:
                    return original(*tuple(call_args), **call_kwargs)
                finally:
                    # Ren'Py can also emit a non-interacting Say immediately
                    # before a menu (a question spoken by a character).
                    pending = bridge.current_dialogue
                    if keep_for_menu and pending is not None:
                        pending["question_node"] = node
                    elif (not interact and pending is not None and node is not None
                          and node.__class__.__name__ in ("Say", "TranslateSay")
                          and not getattr(node, "interact", True)):
                        following = getattr(node, "next", None)
                        if following is not None and following.__class__.__name__ == "EndTranslate":
                            following = getattr(following, "next", None)
                        if following is not None and following.__class__.__name__ == "Menu":
                            pending["question_node"] = following
                        else:
                            bridge.current_dialogue = None
                    else:
                        bridge.current_dialogue = None

            wrapped_say._en_cn_live_translator_say = True
            return wrapped_say

        @staticmethod
        def _visible_menu_caption(entry):
            try:
                caption = getattr(entry, "caption")
            except Exception:
                try:
                    caption = entry[0]
                except Exception:
                    return None
            return caption if isinstance(caption, _lt_text_types) else None

        def _clear_menu_context(self):
            self.menu_waiting.clear()
            self.menu_sources.clear()
            # Ren'Py may keep Text objects in its screen cache after closing.
            # Their weak widget references must not retain old menu actions.
            for widget_id, binding in list(self.ui_bindings.items()):
                if binding.get("kind") == "menu":
                    self.ui_bindings.pop(widget_id, None)

        def _discard_menu_binding(self, identity):
            for key, waiting in list(self.menu_waiting.items()):
                entries = waiting.get("entries", {})
                entries.pop(identity, None)
                if not entries:
                    self.menu_waiting.pop(key, None)

        @staticmethod
        def _menu_caption_layers(caption):
            # Screens may reorder or filter choices, then decorate the label.
            # Strip only complete outside layers, preserving their exact order.
            body, prefix, suffix = caption, "", ""
            layers = {}
            for unused in range(12):
                control = re.search(r" \((?:F|R|S|B|I|disabled)\)\Z", body)
                if control:
                    suffix = control.group() + suffix
                    body = body[:control.start()]
                else:
                    opening = re.match(
                        r"^\{(b|i|u|s|color|font|size|outlinecolor)(?:=[^{}\[\]%\\\r\n]+)?\}",
                        body, re.I)
                    if not opening:
                        break
                    close = "{/" + opening.group(1).lower() + "}"
                    if not body.lower().endswith(close):
                        break
                    inner = body[opening.end():-len(close)]
                    if close in inner.lower():
                        break
                    prefix += opening.group()
                    suffix = body[-len(close):] + suffix
                    body = inner
                if not body.strip():
                    break
                layers[body] = (prefix, suffix)
            return layers

        def _ambiguous_menu_source(self, metadata):
            if not metadata.get("duplicate"):
                return False
            if metadata.get("different_sources"):
                return True
            # No verified action -> script index for these identical labels.
            # Recheck after a cache reload, before applying any late response.
            source = self._canonical_key_text(metadata["source"])
            entries = getattr(self, "cache_fallback_groups", {}).get(source, {}).get("menu", {})
            if len(_lt_python_set(v for _, v in entries.values())) > 1:
                return True
            return len(entries) < 2 and self._cache_key("menu", source) not in self.cache

        def _source_caption(self, entry, position=None, item_count=None):
            identity = id(entry)
            metadata = self.menu_sources.get(identity)
            if metadata is not None:
                if (self._visible_menu_caption(entry) == metadata.get("visible_caption")
                        and ("action" not in metadata or
                             self._menu_entry_action(entry)[1] is metadata["action"])):
                    return metadata
                self.menu_sources.pop(identity, None)
                self._discard_menu_binding(identity)
            caption = self._visible_menu_caption(entry)
            if not isinstance(caption, _lt_text_types) or not caption or "\x00" in caption:
                return None
            metadata = {
                "source": self._source_layer_menu_text(caption), "context": self._native_context(), "node_id": None,
                "branch_path": self._derive_path("current", "/menu"),
                "visible_caption": caption,
            }
            node = self._current_ast_node()
            if node is not None and node.__class__.__name__ == "Menu":
                index_by_identity = {}
                if not self.directory_mode:
                    try:
                        unused_nodes, index_by_identity = self._script_index()
                    except Exception:
                        pass
                candidates, decorated = [], []
                layers = self._menu_caption_layers(caption)
                for index, item in enumerate(getattr(node, "items", ())):
                    try:
                        raw = item[0]
                    except Exception:
                        continue
                    if not isinstance(raw, _lt_text_types) or not raw:
                        continue
                    source = self._source_layer_menu_text(raw)
                    labels = [raw, source]
                    if caption not in labels:
                        labels.append(self._expand_translation(raw))
                        if source != raw:
                            labels.append(self._expand_translation(source))
                    if caption in labels:
                        candidates.append((index, source, None))
                    elif layers:
                        matches = [label for label in labels if label in layers]
                        if matches:
                            decorated.append((index, source, max(matches, key=len)))
                # The number of entries is never evidence of their order.
                # Prefer exact labels. An added shortcut may itself have
                # been part of a different original label, so require uniqueness.
                if not candidates:
                    candidates = decorated
                if candidates:
                    index, raw, body = candidates[0]
                    if body is not None:
                        metadata["menu_decoration"] = (body,) + layers[body]
                    metadata["source"] = raw
                if len(candidates) > 1:
                    metadata["duplicate"] = True
                    metadata["different_sources"] = any(c[1:] != candidates[0][1:] for c in candidates[1:])
                elif len(candidates) == 1:
                    node_id = self._node_id(node, index_by_identity, "#menu:" + str(index))
                    metadata.update({
                        "context": self._entry_context(node_id),
                        "node_id": node_id,
                        "branch_path": self._derive_path("current", "/menu:" + str(index)),
                    })
            self.menu_sources[identity] = metadata
            return metadata

        @staticmethod
        def _menu_entry_action(entry):
            try:
                return True, getattr(entry, "action")
            except Exception:
                try:
                    if not isinstance(entry, _lt_text_types) and len(entry) >= 2:
                        return True, entry[1]
                except Exception:
                    pass
            return False, None

        def _menu_translation(self, source, translation, visible_source=None, expand=True,
                              decoration=None):
            expanded = self._expand_translation(translation) if expand else translation
            source_tags = self._ui_tag_signature(source)
            if source_tags is None or source_tags != self._ui_tag_signature(expanded):
                # Old caches may contain translated {color=...} names or broken
                # numeric templates. Keep the native caption and its action.
                return None
            value = self._display_text(expanded)
            controls = (" (F)", " (R)", " (S)", " (B)", " (I)", " (disabled)")
            control_source = visible_source if isinstance(visible_source, _lt_text_types) else source
            prefix, suffix = "", ""
            if decoration is not None:
                control_source, prefix, suffix = decoration
            positions = []
            for token in controls:
                offset = 0
                while True:
                    offset = control_source.find(token, offset)
                    if offset < 0:
                        break
                    positions.append((offset, token))
                    offset += len(token)
            positions.sort()
            required = [token for unused_position, token in positions]
            for token in controls:
                marker = token[1:]
                body = token[2:-1]
                value = value.replace(token, "").replace(marker, "")
                value = value.replace(u" " + u"\uff08" + body + u"\uff09", "")
                value = value.replace(u"\uff08" + body + u"\uff09", "")
                fullwidth = {"F": u"\uff26", "R": u"\uff32", "S": u"\uff33",
                             "B": u"\uff22", "I": u"\uff29"}.get(body)
                if fullwidth is not None:
                    value = value.replace(u" " + u"\uff08" + fullwidth + u"\uff09", "")
                    value = value.replace(u"\uff08" + fullwidth + u"\uff09", "")
            return prefix + (value.rstrip() if required else value) + "".join(required) + suffix

        def _replace_menu_caption(self, items, position, entry, source, translation):
            if (
                not isinstance(items, _lt_python_list)
                or position < 0 or position >= len(items)
                or items[position] is not entry
            ):
                return entry, False
            visible_source = self._visible_menu_caption(entry)
            if visible_source is None:
                visible_source = source
            display = self._menu_translation(
                source, translation, visible_source,
                decoration=self.menu_sources.get(id(entry), {}).get("menu_decoration"))
            if display is None:
                return entry, False
            replacement = entry
            if isinstance(entry, tuple):
                values = _lt_python_list(entry)
                if not values:
                    return entry, False
                values[0] = display
                try:
                    replacement = entry.__class__(tuple(values))
                except Exception:
                    replacement = tuple(values)
                attributes = getattr(entry, "__dict__", None)
                if isinstance(attributes, _lt_python_dict):
                    for name, value in attributes.items():
                        try:
                            setattr(replacement, name, value)
                        except Exception:
                            pass
                try:
                    replacement.caption = display
                except Exception:
                    pass
                items[position] = replacement
                changed = items[position] is replacement and replacement[0] == display
            elif isinstance(entry, _lt_python_list):
                if not entry:
                    return entry, False
                entry[0] = display
                try:
                    entry.caption = display
                except Exception:
                    pass
                changed = entry[0] == display
            else:
                try:
                    entry.caption = display
                    changed = getattr(entry, "caption") == display
                except Exception:
                    changed = False
            if changed:
                metadata = self.menu_sources.pop(id(entry), None)
                if metadata is not None:
                    metadata["visible_caption"] = display
                    self.menu_sources[id(replacement)] = metadata
            return replacement, changed

        def _prepare_menu(self, items, screen_caption=False, screen_scope=None):
            if not self._native_language_active():
                return items
            if not isinstance(items, (_lt_python_list, tuple)):
                return items
            if isinstance(items, tuple):
                items = _lt_python_list(items)
            prediction_sent = False
            for position, entry in enumerate(items):
                previous_metadata = self.menu_sources.get(id(entry))
                found_action, action = self._menu_entry_action(entry)
                if not found_action:
                    continue
                metadata = self._source_caption(entry, position, len(items))
                if metadata is None:
                    continue
                if screen_caption:
                    # A caption may be a comparison key, resource name, or
                    # dictionary key in custom screens. Preserve it exactly;
                    # render hooks translate only a real visible Text widget.
                    metadata.update(screen_caption=True, menu_scope=screen_scope, entry=entry, items=items,
                                    position=position, action=action)
                    continue
                if self._ambiguous_menu_source(metadata):
                    continue
                already_seen = metadata is previous_metadata
                source = metadata["source"]
                context = metadata.get("context")
                if not already_seen:
                    self._record_runtime_progress(
                        "menu", source, context,
                        metadata.get("node_id") or context or "renpy-visible-menu")
                    route_node = self._current_ast_node() if self.directory_mode and not prediction_sent else None
                    capture_id = self._report_capture(
                        "menu", source, context, None, None,
                        metadata.get("node_id"), metadata.get("branch_path"),
                        route_anchor=route_node is not None)
                    if route_node is not None:
                        prediction_sent = self._report_route_prediction(
                            route_node, capture_id, "menu", source, context,
                            metadata.get("node_id") or metadata.get("branch_path") or context or "bridge-visible-menu")
                cached = self._cached("menu", source, context)
                if cached is not None:
                    replacement, changed = self._replace_menu_caption(
                        items, position, entry, source, cached)
                    if changed and not metadata.get("cache_acknowledged"):
                        self._report_translation_applied(
                            "cache", "menu", source, context,
                            "applied", 1, 1, 0, "cache")
                        metadata["cache_acknowledged"] = True
                    elif not changed:
                        self._report_translation_applied(
                            "cache", "menu", source, context,
                            "failed", 0, 1, 1, "set_text_failed")
                    continue
                key = self._cache_key("menu", source, context)
                waiting = self.menu_waiting.get(key)
                if waiting is None:
                    waiting = {
                        "source": source,
                        "context": context,
                        "node_id": metadata.get("node_id"),
                        "branch_path": metadata.get("branch_path"),
                        "stable_since": self._clock(),
                        "requested": False,
                        "retry_not_before": 0.0,
                        "next_capture_at": self._clock() + self.capture_heartbeat_interval,
                        "entries": {},
                    }
                    self.menu_waiting[key] = waiting
                waiting["entries"][id(entry)] = (
                    items, position, entry, action, metadata.get("visible_caption"))
            return items

        def _make_show_screen_wrapper(self, original):
            bridge = self

            @functools.wraps(original)
            def wrapped_show_screen(*args, **kwargs):
                items = kwargs.get("items")
                positional = items is None and len(args) >= 2
                if positional:
                    items = args[1]
                if bridge.menu_depth > 0 or items is not None:
                    name = kwargs.get("_tag") or (args[0] if args else kwargs.get("_screen_name"))
                    scope = (name, kwargs.get("_layer")) if isinstance(name, _lt_text_types) and name else None
                    prepared = bridge._prepare_menu(items, screen_caption=True, screen_scope=scope)
                    if prepared is not items:
                        if positional:
                            changed = _lt_python_list(args)
                            changed[1] = prepared
                            args = tuple(changed)
                        else:
                            kwargs = _lt_python_dict(kwargs)
                            kwargs["items"] = prepared
                return original(*args, **kwargs)

            wrapped_show_screen._en_cn_live_translator_screen = True
            return wrapped_show_screen

        def _make_call_screen_wrapper(self, original):
            bridge = self

            @functools.wraps(original)
            def wrapped_call_screen(*args, **kwargs):
                name = args[0] if args else kwargs.get("_screen_name")
                if not isinstance(name, _lt_text_types) or not name:
                    return original(*args, **kwargs)
                previous = bridge.called_choice_screen
                scope = (kwargs.get("_tag") or name, kwargs.get("_layer"))
                bridge.called_choice_screen = scope
                try:
                    return original(*args, **kwargs)
                finally:
                    bridge.called_choice_screen = previous
                    for widget_id, binding in list(bridge.ui_bindings.items()):
                        if binding.get("called_screen") is scope:
                            bridge.ui_bindings.pop(widget_id, None)

            wrapped_call_screen._en_cn_live_translator_call_screen = True
            return wrapped_call_screen

        @staticmethod
        def _called_screen_displayable(scope):
            try:
                return renpy.display.screen.get_screen(scope[0], scope[1])
            except Exception:
                return None

        def _observe_called_choice_button(self, button):
            scope = self.called_choice_screen
            if (scope is None or self.menu_depth or self._ui_predicting()
                    or not self._native_language_active()):
                return
            widget = getattr(button, "_main", None)
            action = getattr(button, "action", None)
            store = renpy.store
            action_type = type(action)
            if (action_type is not getattr(store, "Jump", None)
                    and action_type is not getattr(store, "Call", None)
                    and not (action_type is getattr(store, "Return", None)
                             and getattr(action, "value", None) is not None)):
                return
            screen = self._called_screen_displayable(scope)
            if screen is None or renpy.display.screen.current_screen() is not screen:
                return
            actual = self._ui_snapshot(widget)
            if actual is None:
                return
            generation = self._ui_generation(widget)
            binding = self.ui_bindings.get(id(widget))
            if (binding is not None and binding.get("called_screen") is scope
                    and binding.get("generation") == generation and binding.get("expected") == actual
                    and self._screen_menu_binding_active(binding)):
                binding["last_seen_at"] = self._clock()
            else:
                # Text already contains the screen's own substitutions. Capture
                # it at this boundary and do not evaluate the scope again.
                if not self._eligible_ui_text(actual):
                    return
                location = self._ui_source_hint(widget) or "renpy-screen:" + self._bounded_path(scope[0])
                binding = self._register_ui_binding(widget, generation, actual, actual)
                if binding is None:
                    return
                context = self._entry_context(location)
                binding.update(kind="menu", context=context, node_id=location,
                               called_screen=scope, screen_ref=weakref.ref(screen),
                               button_ref=weakref.ref(button), button_action=action,
                               stable_since=self._clock(), requested=False)
                self._record_runtime_progress("menu", actual, context, location)
                self._report_capture("menu", actual, context, None, None, location, "current/menu")
            cached = self._cached("menu", binding["source"], binding.get("context"))
            if cached is not None and cached != binding.get("translation"):
                self._apply_ui_binding(binding, cached)

        def _make_choice_button_render_wrapper(self, original):
            bridge = self

            @functools.wraps(original)
            def wrapped_render(button, *args, **kwargs):
                try:
                    bridge._observe_called_choice_button(button)
                except Exception:
                    pass
                if not bridge.menu_sources:
                    return original(button, *args, **kwargs)
                previous = getattr(bridge, "_rendering_choice_button", None)
                bridge._rendering_choice_button = button
                try:
                    return original(button, *args, **kwargs)
                finally:
                    bridge._rendering_choice_button = previous

            wrapped_render._en_cn_live_translator_choice_button = True
            return wrapped_render

        def _make_menu_wrapper(self, original, prepare_raw=False):
            bridge = self

            @functools.wraps(original)
            def wrapped_menu(*args, **kwargs):
                interact = kwargs.get("interact", args[2] if len(args) >= 3 else True)
                predict_only = kwargs.get("predict_only", args[13] if len(args) >= 14 else False)
                if predict_only:
                    return original(*args, **kwargs)
                top_level = bridge.menu_depth == 0
                if top_level:
                    # Keep only the prompt rendered for this exact menu. Its
                    # cache identity stays dialogue, including native scope.
                    pending = bridge.current_dialogue
                    owner = pending.get("question_node") if pending else None
                    if owner is not None and owner is bridge._current_ast_node():
                        location = bridge._node_id(owner, {}, "#menu:narration")
                        if location:
                            pending["node_id"] = location
                        pending["next_capture_at"] = 0.0
                    else:
                        bridge.current_dialogue = None
                    bridge._clear_menu_context()
                bridge.menu_depth += 1
                try:
                    if prepare_raw:
                        items = kwargs.get("items", args[0] if args else None)
                        screen = kwargs.get("screen", args[11] if len(args) >= 12 else "choice")
                        has_screen = getattr(renpy, "has_screen", None)
                        if not callable(has_screen) or not has_screen(screen):
                            protected = bridge._protect_raw_menu_identity(items)
                            prepared = (bridge._prepare_menu(protected)
                                        if protected is not None else items)
                            if prepared is not items:
                                if args:
                                    changed = _lt_python_list(args)
                                    changed[0] = prepared
                                    args = tuple(changed)
                                else:
                                    kwargs = _lt_python_dict(kwargs)
                                    kwargs["items"] = prepared
                    return original(*args, **kwargs)
                finally:
                    bridge.menu_depth = max(0, bridge.menu_depth - 1)
                    if bridge.menu_depth == 0 and interact:
                        bridge.current_dialogue = None
                        bridge._clear_menu_context()

            wrapped_menu._en_cn_live_translator_menu = True
            return wrapped_menu

        @staticmethod
        def _protect_raw_menu_identity(items):
            # ui.menu creates ChoiceReturn(label, value, location) only after
            # receiving this list. Preserve that original identity before a
            # cached display caption is substituted. Keep caller-owned items
            # and existing ChoiceReturn/action objects untouched.
            if not isinstance(items, (_lt_python_list, tuple)):
                return None
            choice_return = getattr(getattr(renpy, "ui", None), "ChoiceReturn", None)
            if not isinstance(choice_return, type):
                return None
            try:
                location = getattr(renpy.game.context(), "current", None)
                result = []
                for entry in items:
                    label, value = entry
                    if value is not None and not isinstance(value, choice_return):
                        value = choice_return(label, value, location)
                    result.append((label, value))
                return result
            except Exception:
                # Without a known native identity API, keep the native labels.
                return None

        def _make_display_menu_wrapper(self, original):
            return self._make_menu_wrapper(original, True)

        @staticmethod
        def _hook(container, attribute, marker, factory):
            if container is None:
                return
            try:
                current = getattr(container, attribute, None)
                if not callable(current) or getattr(current, marker, False):
                    return
                setattr(container, attribute, factory(current))
            except Exception:
                pass

        def _install_game_resource_compatibility(self):
            # This exact release references six castle variants it never shipped.
            # Keep the adapter scoped to the verified original scripts; do not
            # guess fallback artwork for other games, versions or missing files.
            expected = {
                "script.rpyc": "43bbe4cb8cf4bf4afa63da3e40b570606966430c109129abcd12836532effa42",
                "loc_center.rpyc": "0059301598de1ad774a0e6997331c1c6cf82194813b17789a1611cfbfe461701",
            }
            try:
                directory = getattr(renpy.config, "gamedir", "")
                if not directory:
                    return
                for name, digest in expected.items():
                    with open(os.path.join(directory, name), "rb") as stream:
                        data = stream.read(1024 * 1024 + 1)
                    if len(data) > 1024 * 1024 or hashlib.sha256(data).hexdigest() != digest:
                        return
                easy = getattr(renpy, "easy", None)
                original = getattr(easy, "dynamic_image", None)
                if not callable(original) or getattr(original, "_en_cn_castle_variants", False):
                    return
                aliases, templates = {}, set()
                for index in range(1, 7):
                    stem = "images/zam_" + str(index) + "_"
                    templates.add(stem + "[daytime].webp")
                    for absent, existing in (("morning", "day"), ("night", "evening")):
                        missing, replacement = stem + absent + ".webp", stem + existing + ".webp"
                        if not renpy.loader.loadable(missing) and renpy.loader.loadable(replacement):
                            aliases[missing] = replacement
                if not aliases:
                    return
            except Exception:
                return
            reported = set()
            bridge = self
            @functools.wraps(original)
            def dynamic_image(name, scope=None, prefix=None, search=None):
                if not isinstance(name, _lt_text_types) or name not in templates:
                    return original(name, scope, prefix=prefix, search=search)
                attempts = search if search is not None else []
                start = len(attempts)
                result = original(name, scope, prefix=prefix, search=attempts)
                if result is not None:
                    return result
                for missing in attempts[start:]:
                    replacement = aliases.get(missing)
                    if replacement is None or not renpy.loader.loadable(replacement):
                        continue
                    if missing not in reported:
                        reported.add(missing)
                        bridge.outbound.put({"type": "bridge_status", "id": "0", "kind": "status",
                            "text": "游戏缺少场景图片 " + missing + "，暂用同场景已有图片 " + replacement + "。游戏时间与剧情状态保持原样。"})
                    # Use the real asset identity so enhancement/prediction reads
                    # the existing source instead of retrying the absent filename.
                    return renpy.display.im.Image(replacement)
                return result
            dynamic_image._en_cn_castle_variants = True
            easy.dynamic_image = dynamic_image

        def _install_hooks(self):
            self._report_native_language_state()
            self._install_game_resource_compatibility()
            character = getattr(renpy, "character", None)
            exports = getattr(renpy, "exports", None)
            store = getattr(renpy, "store", None)
            self._hook(character, "display_say", "_en_cn_live_translator_say", self._make_say_wrapper)
            self._hook(renpy, "display_say", "_en_cn_live_translator_say", self._make_say_wrapper)
            self._hook(exports, "display_say", "_en_cn_live_translator_say", self._make_say_wrapper)
            self._hook(renpy, "display_menu", "_en_cn_live_translator_menu", self._make_display_menu_wrapper)
            self._hook(exports, "display_menu", "_en_cn_live_translator_menu", self._make_display_menu_wrapper)
            self._hook(store, "menu", "_en_cn_live_translator_menu", self._make_display_menu_wrapper)
            self._hook(store, "nvl_menu", "_en_cn_live_translator_menu", self._make_menu_wrapper)
            self._hook(renpy, "show_screen", "_en_cn_live_translator_screen", self._make_show_screen_wrapper)
            self._hook(exports, "show_screen", "_en_cn_live_translator_screen", self._make_show_screen_wrapper)
            display = getattr(renpy, "display", None)
            self._hook(getattr(display, "screen", None), "show_screen",
                       "_en_cn_live_translator_screen", self._make_show_screen_wrapper)
            self._hook(renpy, "call_screen", "_en_cn_live_translator_call_screen", self._make_call_screen_wrapper)
            self._hook(exports, "call_screen", "_en_cn_live_translator_call_screen", self._make_call_screen_wrapper)
            button_type = getattr(getattr(display, "behavior", None), "Button", None)
            self._hook(button_type, "render", "_en_cn_live_translator_choice_button",
                       self._make_choice_button_render_wrapper)
            text_module = getattr(getattr(renpy, "text", None), "text", None)
            text_type = getattr(text_module, "Text", None)
            self._hook(text_type, "set_text",
                       "_en_cn_live_translator_text_set",
                       self._make_text_set_text_wrapper)
            self._hook(text_type, "render",
                       "_en_cn_live_translator_text_render",
                       self._make_text_render_wrapper)


    # Older Ren'Py executes ``python hide`` with separate globals (the save
    # store) and locals. Imports above land in the hidden locals, but methods
    # otherwise keep the save store as their globals. Bind every method to
    # that same private dictionary before initialization; nested callbacks
    # then inherit it as well, without publishing modules or the bridge in
    # the save store or replacing any game-owned names.
    def _lt_bind_private_class(_klass, _namespace, _builtins=_lt_builtins,
                               _function_type=_lt_builtins.type(lambda: None)):
        for _name, _descriptor in _klass.__dict__.items():
            _wrapper = None
            _function = _descriptor
            if _builtins.isinstance(_descriptor, _builtins.staticmethod):
                _wrapper = _builtins.staticmethod
                _function = _descriptor.__get__(None, _klass)
            elif _builtins.isinstance(_descriptor, _builtins.classmethod):
                _wrapper = _builtins.classmethod
                _method = _descriptor.__get__(None, _klass)
                _function = _builtins.getattr(_method, "__func__",
                    _builtins.getattr(_method, "im_func", None))
            if not _builtins.isinstance(_function, _function_type):
                continue
            _code = _builtins.getattr(_function, "__code__",
                _builtins.getattr(_function, "func_code", None))
            _defaults = _builtins.getattr(_function, "__defaults__",
                _builtins.getattr(_function, "func_defaults", None))
            _closure = _builtins.getattr(_function, "__closure__",
                _builtins.getattr(_function, "func_closure", None))
            _bound = _function_type(_code, _namespace, _function.__name__,
                                   _defaults, _closure)
            _bound.__dict__.update(_function.__dict__)
            _bound.__module__ = _function.__module__
            _builtins.setattr(_klass, _name,
                _wrapper(_bound) if _wrapper is not None else _bound)

    _lt_private_namespace = locals()
    _lt_private_namespace["__builtins__"] = _lt_builtins.__dict__
    # Ren'Py rewrites literal/comprehension containers to these globals. Bridge
    # bookkeeping is private runtime state, so use ordinary Python containers
    # rather than putting rollback-aware containers in the player's store.
    _lt_private_namespace["__renpy__dict__"] = _lt_python_dict
    _lt_private_namespace["__renpy__list__"] = _lt_python_list
    _lt_private_namespace["__renpy__set__"] = _lt_python_set
    if "renpy" not in _lt_private_namespace and "renpy" in globals():
        _lt_private_namespace["renpy"] = globals()["renpy"]
    _lt_bind_private_class(_TranslatorLabBridge, _lt_private_namespace)
    if "_LtQueueModule" in _lt_private_namespace:
        _lt_bind_private_class(_LtQueueModule.Queue, _lt_private_namespace)

    _en_cn_live_translator_bridge = _TranslatorLabBridge()
    _en_cn_live_translator_bridge.start()
