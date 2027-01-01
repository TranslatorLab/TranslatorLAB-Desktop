extends Node
## Uses the desktop translator's existing loopback JSON-lines protocol.

const SCAN_MS := 140
const STABLE_MS := 200
const MAX_PENDING := 18
const MAX_WAIT_MS := 60000
const MAX_WIRE_BYTES := 131072
const EVENT_PARAGRAPH := "res://scripts/run/EventParagraph.gd"
const LOCAL_PROFILE := "event-paragraph-v1"
const LOCAL_SCRIPT := "res://scripts/LocalText.gd"
const MAX_SNAPSHOT_BYTES := 16 * 1024 * 1024

class Binding:
    var control: Control
    var source: String
    var kind: String
    var context: String
    var event_paragraph: bool
    var due: int
    var request_id: String
    var translated: String

var _custom_paragraph := false
var _port: int
var _peer := StreamPeerTCP.new()
var _incoming := PackedByteArray()
var _outgoing := PackedByteArray()
var _ready_for_lookup := false
var _next_connect := 0
var _connect_deadline := 0
var _next_scan := 0
var _sequence := 0
var _bindings: Dictionary[int, Binding] = {}
var _pending: Dictionary[String, Binding] = {}
var _letters := RegEx.new()
var _tags := RegEx.new()
var _cjk := RegEx.new()
var _fallback: Font
var _fonts: Dictionary[int, Font] = {}
var _ui: Dictionary[String, String] = {}
var _dialogue: Dictionary[String, String] = {}
var _outputs: Dictionary[String, bool] = {}
var _templates: Array[PackedStringArray] = []
var _fields := RegEx.new()
var _amount := RegEx.new()
var _level_row := RegEx.new()
var _floor_row := RegEx.new()
var _snapshot: Dictionary = {}
var _table_id := 0

func _ready() -> void:
    _custom_paragraph = OS.get_environment("EN_CN_LT_GODOT_PROFILE") == LOCAL_PROFILE
    _port = OS.get_environment("EN_CN_LT_PORT").to_int()
    if _port < 1 or _port > 65535:
        set_process(false)
        return
    process_mode = Node.PROCESS_MODE_ALWAYS
    _letters.compile(r"\p{L}")
    _tags.compile(r"\[/?[A-Za-z][^\[\]\r\n]*\]")
    _cjk.compile(r"[\p{Han}\p{Hiragana}\p{Katakana}\p{Hangul}]")
    if _custom_paragraph:
        _amount.compile(r"(?:[\s%·×↑↓→›+\-–/()\d]|(?<=\d)[GC])+$")
        _fields.compile(r"\{[a-zA-Z0-9_]+\}")
        _level_row.compile(r"\A(.{1,128})( [0-9]+ · [0-9]+ / [0-9]+)\z")
        _floor_row.compile(r"\A(.{1,128})( [0-9]+ / [0-9]+ · )(.{1,128})( [IVXLCDM]{1,12})\z")
        _load_snapshot()
        if not _snapshot.is_empty():
            get_tree().node_added.connect(_control_added)
    for path in [OS.get_environment("EN_CN_LT_FONT_PATH"), OS.get_environment("EN_CN_LT_GODOT_FONT_FALLBACK")]:
        if path.is_empty():
            continue
        var font := FontFile.new()
        if font.load_dynamic_font(path) == OK and font.has_char(0x4E2D):
            _fallback = font
            break

# This game's LocalText autoload has already installed its English table.
# Replace only verified messages in memory, before scenes call tr() or format
# prices, descriptions and event text. Do not change locale or saved settings.
func _load_snapshot() -> void:
    if OS.get_environment("EN_CN_LT_SOURCE_LANGUAGE") not in ["auto", "en"]:
        return
    var path := OS.get_executable_path().get_base_dir().path_join("live_translator_text.json")
    var file := FileAccess.open(path, FileAccess.READ)
    if not file or file.get_length() > MAX_SNAPSHOT_BYTES:
        return
    var json := JSON.new()
    if json.parse(file.get_as_text()) != OK:
        return
    var data: Variant = json.data
    var target := OS.get_environment("EN_CN_LT_TARGET_LANGUAGE")
    if not data is Dictionary or data.get("profile") != LOCAL_PROFILE or data.get("locale") != "en" \
            or target.is_empty() or target == "en" or data.get("target") != target:
        return
    _snapshot = data
    _sync_table()

func _sync_table() -> void:
    var local := get_node_or_null("/root/LocalText")
    var script: Script = local.get_script() if local != null else null
    var active: Translation
    if script and script.resource_path == LOCAL_SCRIPT and TranslationServer.get_locale() == "en":
        var tables: Variant = local.get("_added")
        if tables is Array:
            for table: Variant in tables:
                if table is Translation and table.locale == "en":
                    active = table
                    break
    # Settings can remove and reload LocalText's Translation resources.
    var id := active.get_instance_id() if active else 0
    if id == _table_id:
        return
    _table_id = id
    _clear_pending()
    _bindings.clear()
    _outputs.clear()
    _templates.clear()
    _ui.clear()
    _dialogue.clear()
    if active:
        _install_entries(active, _snapshot.get("entries", []), false)
        _install_entries(active, _snapshot.get("fallbacks", []), true)
        _read_map(_snapshot.get("ui"), _ui)
        _read_map(_snapshot.get("dialogue"), _dialogue)

func _install_entries(table: Translation, entries: Variant, fallback: bool) -> void:
    if not entries is Array:
        return
    var skill := RegEx.new()
    skill.compile(r"\Askill\.[a-zA-Z0-9_]{1,64}\.(name|effect)\z")
    for entry: Variant in entries:
        if not entry is Array or entry.size() != 3 or not entry[0] is String \
                or entry[0].is_empty() or entry[0].length() > 512 or not _valid_pair(entry[1], entry[2]):
            continue
        var key: String = entry[0]
        if key == "ui.pile.title":
            continue
        var original := String(table.get_message(key))
        var translated: String = entry[2]
        if fallback:
            if not skill.search(key) or not original.is_empty() or TranslationServer.translate(key) != key:
                continue
        elif original.strip_edges() != entry[1]:
            continue
        else:
            translated = _with_spacing(original, translated)
        table.add_message(key, translated)
        _remember_output(entry[2])

func _with_spacing(original: String, translated: String) -> String:
    var leading := original.length() - original.strip_edges(true, false).length()
    return original.left(leading) + translated + original.substr(original.strip_edges(false, true).length())

func _read_map(values: Variant, destination: Dictionary[String, String]) -> void:
    if values is Dictionary:
        for source: Variant in values:
            if _valid_pair(source, values[source]):
                destination[source] = values[source]
                _remember_output(values[source])

func _valid_pair(source: Variant, value: Variant) -> bool:
    return source is String and value is String and source != value \
        and source.length() <= 6000 and value.length() <= 6000 \
        and not source.strip_edges().is_empty() and not value.strip_edges().is_empty() \
        and _markup(source) == _markup(value)

func _remember_output(value: String) -> void:
    if _outputs.has(value):
        return
    _outputs[value] = true
    if value.contains("{"):
        var parts := _fields.sub(value, "\u001e", true).split("\u001e")
        if parts.size() > 1 and _letters.search("".join(parts)):
            _templates.append(parts)

# Match only literal pieces of a translated format. A substituted item name
# may legitimately be in English. Never compile game strings as patterns.
func _known_output(text: String) -> bool:
    if _outputs.has(text):
        return true
    for parts in _templates:
        if not text.begins_with(parts[0]) or not text.ends_with(parts[-1]):
            continue
        var offset := parts[0].length()
        for i in range(1, parts.size() - 1):
            var found := text.find(parts[i], offset)
            if found < 0:
                offset = -1
                break
            offset = found + parts[i].length()
        if offset >= 0 and offset <= text.length() - parts[-1].length():
            return true
    return false

func _already_translated(text: String) -> bool:
    if _known_output(text):
        return true
    # Shop, inventory and status rows join translated labels with counts.
    for piece in text.replace("\n", " · ").split(" · ", false):
        var label := _amount.sub(piece.strip_edges(), "").strip_edges()
        if _letters.search(label) and not _known_output(label) and not _known_output(piece):
            return false
    return true

# Some controls assemble English components directly instead of calling tr().
# Preserve the exact counters, separators and Roman map number.
func _ui_row(text: String) -> String:
    if text.contains(" · "):
        var level := _level_row.search(text)
        if level and _ui.has("Level") and level.get_string(1) in ["Level", _ui["Level"]]:
            return _ui["Level"] + level.get_string(2)
        var floor_row := _floor_row.search(text)
        if floor_row and _ui.has("Floor") and _ui.has("Map") \
                and floor_row.get_string(1) in ["Floor", _ui["Floor"]] \
                and floor_row.get_string(3) in ["Map", _ui["Map"]]:
            return _ui["Floor"] + floor_row.get_string(2) + _ui["Map"] + floor_row.get_string(4)
    const DECK := "Deck: up to {rarity}"
    if text.begins_with("Deck: up to ") and _ui.has(DECK):
        var rarity := text.trim_prefix("Deck: up to ")
        if rarity in ["Common", "Rare", "Epic", "Legendary"] and _ui.has(rarity):
            return _ui[DECK].replace("{rarity}", _ui[rarity])
    return ""

func _control_added(node: Node) -> void:
    if node is Control:
        _next_scan = 0

func _process(_delta: float) -> void:
    var now := Time.get_ticks_msec()
    _network(now)
    if (_ready_for_lookup or not _snapshot.is_empty()) and now >= _next_scan:
        _next_scan = now + SCAN_MS
        _scan(now)

func _network(now: int) -> void:
    if _peer.poll() != OK:
        _disconnect(now)
        return
    match _peer.get_status():
        StreamPeerTCP.STATUS_NONE:
            if _ready_for_lookup:
                _disconnect(now)
            if now >= _next_connect:
                _next_connect = now + 900
                _connect_deadline = now + 2500
                _peer.connect_to_host("127.0.0.1", _port)
            return
        StreamPeerTCP.STATUS_CONNECTING:
            if now >= _connect_deadline:
                _disconnect(now)
            return
        StreamPeerTCP.STATUS_ERROR:
            _disconnect(now)
            return
    if _connect_deadline != 0:
        _connect_deadline = 0
        _send({"type": "bridge_hello", "pid": OS.get_process_id()})
    if not _outgoing.is_empty():
        var result := _peer.put_partial_data(_outgoing)
        if result[0] != OK:
            _disconnect(now)
            return
        _outgoing = _outgoing.slice(result[1])
    var available := mini(_peer.get_available_bytes(), 32768)
    if available == 0:
        return
    var result := _peer.get_partial_data(available)
    if result[0] != OK:
        _disconnect(now)
        return
    _incoming.append_array(result[1])
    var end := _incoming.find(10)
    while end >= 0:
        var message: Variant = JSON.parse_string(_incoming.slice(0, end).get_string_from_utf8())
        _incoming = _incoming.slice(end + 1)
        if message is Dictionary:
            _receive(message, now)
        end = _incoming.find(10)
    if _incoming.size() > MAX_WIRE_BYTES:
        _disconnect(now)

func _disconnect(now: int) -> void:
    _peer.disconnect_from_host()
    _incoming.clear()
    _outgoing.clear()
    _ready_for_lookup = false
    _next_connect = now + 900
    _connect_deadline = 0
    _clear_pending()

func _clear_pending() -> void:
    for binding in _pending.values():
        binding.request_id = ""
    _pending.clear()

func _send(message: Dictionary) -> bool:
    var bytes := (JSON.stringify(message) + "\n").to_utf8_buffer()
    if _outgoing.size() + bytes.size() > MAX_WIRE_BYTES:
        return false
    _outgoing.append_array(bytes)
    return true

func _scan(now: int) -> void:
    if not _snapshot.is_empty():
        _sync_table()
    var scene := get_tree().current_scene
    for id in _bindings.keys():
        var binding := _bindings[id]
        if not is_instance_valid(binding.control) or not _belongs_to_scene(binding.control, scene):
            _pending.erase(binding.request_id)
            _bindings.erase(id)
        elif not binding.control.is_visible_in_tree():
            # Keep applied text associated with its source across menu toggles.
            _pending.erase(binding.request_id)
            binding.request_id = ""
            if binding.translated.is_empty():
                _bindings.erase(id)
        elif not binding.request_id.is_empty() and now >= binding.due + MAX_WAIT_MS:
            _pending.erase(binding.request_id)
            binding.request_id = ""
            binding.due = now + STABLE_MS
    if not is_instance_valid(scene):
        return
    var controls := scene.find_children("*", "Control", true, false)
    if scene is Control:
        controls.push_front(scene)
    for control: Control in controls:
        if not control.is_visible_in_tree():
            continue
        var event_paragraph := false
        if not (control is Label or control is RichTextLabel or control is Button):
            if not _custom_paragraph:
                continue
            var script: Script = control.get_script()
            if script == null or script.resource_path != EVENT_PARAGRAPH or not control.has_method("_shape"):
                continue
            event_paragraph = true
        var text := _displayed_text(control, event_paragraph)
        if _table_id and _fallback and text.is_empty() and (control is Label or control is RichTextLabel) \
                and control.visible_ratio < 1.0 and _cjk.search(control.atr(control.text)):
            # The game animates the already localized text. Supply glyphs
            # without writing text or interfering with the typewriter.
            _apply_font(control, false)
        var id := control.get_instance_id()
        var binding: Binding = _bindings.get(id)
        if binding != null and (text.is_empty() or (text != binding.source and text != binding.translated)):
            _pending.erase(binding.request_id)
            _bindings.erase(id)
            binding = null
        if binding != null and text == binding.translated:
            continue
        if text.length() > 6000 or not _letters.search(text):
            continue
        if _custom_paragraph and _amount.sub(text, "").strip_edges().is_empty():
            continue
        if _custom_paragraph and binding != null and not binding.translated.is_empty():
            _display(binding, binding.translated)
            continue
        if binding == null or text != binding.source:
            binding = Binding.new()
            binding.control = control
            binding.source = text
            binding.event_paragraph = event_paragraph
            binding.kind = "dialogue" if event_paragraph else _text_kind(control, scene.scene_file_path)
            binding.context = "godot:" + scene.scene_file_path
            binding.due = now + STABLE_MS
            _bindings[id] = binding
            if _table_id and _prefill(binding):
                continue
        if _ready_for_lookup and binding.request_id.is_empty() and now >= binding.due and _pending.size() < MAX_PENDING:
            _sequence += 1
            var request_id := "gd-" + str(_sequence)
            if _send({"type": "lookup", "id": request_id, "kind": binding.kind,
                    "text": text, "context": binding.context}):
                binding.due = now
                binding.request_id = request_id
                _pending[request_id] = binding

func _prefill(binding: Binding) -> bool:
    var text := binding.source.strip_edges()
    # Native controls can retain a translation key as their text property.
    # Respect the control's translation domain and auto-translate mode.
    if not binding.event_paragraph:
        var rendered := binding.control.atr(binding.source)
        if rendered != binding.source and _outputs.has(rendered.strip_edges()):
            if _fallback and _cjk.search(rendered):
                _apply_font(binding.control, false)
            binding.translated = binding.source
            return true
    var row := _ui_row(text) if binding.kind != "dialogue" else ""
    if row == text or _already_translated(text):
        if _fallback and _cjk.search(text):
            _apply_font(binding.control, binding.event_paragraph)
            if binding.event_paragraph:
                binding.control.call("_shape")
        binding.translated = binding.source
        return true
    var translated: String = _dialogue.get(text, "") if binding.kind == "dialogue" else row
    if translated.is_empty():
        translated = _ui.get(text, "")
    if translated.is_empty():
        return false
    _display(binding, _with_spacing(binding.source, translated))
    return true

func _receive(message: Dictionary, now: int) -> void:
    var type: String = message.get("type", "")
    if type == "bridge_reset":
        _clear_pending()
        _ready_for_lookup = true
        return
    if type != "translation" and type != "translation_failed":
        return
    var id: String = message.get("id", "")
    var binding: Binding = _pending.get(id)
    if binding == null or message.get("text") != binding.source or message.get("kind") != binding.kind \
            or message.get("context") != binding.context:
        return
    _pending.erase(id)
    binding.request_id = ""
    if type == "translation_failed":
        binding.due = now + 10000
        return

    var control := binding.control
    var translated: String = message.get("translation", "")
    if not is_instance_valid(control) or not _belongs_to_scene(control, get_tree().current_scene) or not control.is_visible_in_tree() \
            or _bindings.get(control.get_instance_id()) != binding \
            or _displayed_text(control, binding.event_paragraph) != binding.source:
        _ack(id, "unbound", "control_changed")
        return
    if translated.strip_edges().is_empty() or (control is RichTextLabel and control.bbcode_enabled \
            and _markup(translated) != _markup(binding.source)):
        binding.due = now + 60000
        _ack(id, "failed", "invalid_display_text")
        return

    _display(binding, translated)
    _ack(id, "applied", "")

func _display(binding: Binding, translated: String) -> void:
    var control := binding.control
    if _fallback != null and _cjk.search(translated):
        _apply_font(control, binding.event_paragraph)
    if binding.event_paragraph:
        # Reuse the game's shaping and scroll layout for its custom-drawn paragraph.
        control.set("content", translated)
        control.call("_shape")
    else:
        control.text = translated
    binding.translated = translated

func _ack(id: String, status: String, reason: String) -> void:
    _send({"type": "translation_applied", "id": id, "status": status, "reason": reason,
        "applied": int(status == "applied"), "total": 1, "failed": int(status == "failed")})

func _markup(text: String) -> PackedStringArray:
    var result := PackedStringArray()
    for entry in _tags.search_all(text):
        result.append(entry.get_string())
    return result

func _belongs_to_scene(control: Control, scene: Node) -> bool:
    return is_instance_valid(control) and is_instance_valid(scene) and (scene == control or scene.is_ancestor_of(control))

func _text_kind(control: Control, scene_path: String) -> String:
    if control is BaseButton:
        return "menu"
    var role := str(control.name).to_lower()
    if role.ends_with("caption"):
        return "menu"
    if role.contains("dialog") or role.contains("narrat") or role.contains("subtitle"):
        return "dialogue"
    var story := scene_path.ends_with("/intro.tscn") or scene_path.ends_with("/story_player.tscn")
    if story and (control is RichTextLabel or role == "line" or role == "name"
            or role.contains("dialog") or role.contains("body")):
        return "dialogue"
    return "ui"

func _displayed_text(control: Control, event_paragraph: bool) -> String:
    if event_paragraph:
        return control.get("content")
    if (control is Label or control is RichTextLabel) and control.visible_ratio < 1.0:
        return ""
    return control.text

func _apply_font(control: Control, event_paragraph: bool) -> void:
    if event_paragraph:
        var original := control.get_theme_font("font", control.get("variation"))
        var fallback := _with_fallback(original)
        if fallback != original:
            control.add_theme_font_override("font", fallback)
        return
    if control is Label and control.label_settings != null and control.label_settings.font != null:
        var font := _with_fallback(control.label_settings.font)
        if font != control.label_settings.font:
            var settings: LabelSettings = control.label_settings.duplicate()
            settings.font = font
            control.label_settings = settings
        return
    var slots := ["normal_font", "bold_font", "italics_font", "bold_italics_font", "mono_font"] \
        if control is RichTextLabel else ["font"]
    for slot: String in slots:
        var original := control.get_theme_font(slot)
        var fallback := _with_fallback(original)
        if fallback != original:
            control.add_theme_font_override(slot, fallback)

func _with_fallback(original: Font) -> Font:
    if original == null:
        return _fallback
    if original == _fallback or original.fallbacks.has(_fallback):
        return original
    var id := original.get_instance_id()
    if _fonts.has(id):
        return _fonts[id]
    var blended := FontVariation.new()
    blended.base_font = original
    blended.fallbacks = original.fallbacks + [_fallback]
    if _fonts.size() < 64:
        _fonts[id] = blended
    return blended
