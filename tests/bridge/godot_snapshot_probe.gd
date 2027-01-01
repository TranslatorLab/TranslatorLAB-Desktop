extends SceneTree

var failures := 0

func check(ok: bool, label: String) -> void:
    if not ok:
        print("FAIL ", label)
        failures += 1

func _initialize() -> void:
    call_deferred("exercise")

func exercise() -> void:
    var bridge := root.get_node("TranslatorLab")
    var local := root.get_node("LocalText")
    bridge.set_process(false)
    if OS.get_environment("PROBE_CASE") != "ready":
        check(bridge._table_id == 0 and tr("shop.name") == "Shop", "inactive snapshot")
    else:
        check(tr("shop.name") == "商店", "translated before first scene")
        check(tr("log.reward") == "  获得 ", "spacing")
        check(tr("shop.changed") == "Updated", "key and source must agree")
        check(tr("shop.missing") == "shop.missing" and tr("skill.a.b.name") == "skill.a.b.name", "unknown keys")
        check(tr("skill.m12.name") == "羽毛" and tr("skill.m12.effect") == "加速", "skill fallback")
        check(tr("skill.d1.name") == "Already present", "existing skill preserved")
        check(tr("ui.pile.title") == "{pile} ({count})", "variable-only format")
        check(local._added[0].get_message("shop.name") == "Boutique", "other locale")
        var panel := Control.new()
        root.add_child(panel)
        current_scene = panel
        var button := Button.new()
        button.text = " Resume "
        var original := button.get_theme_font("font")
        panel.add_child(button)
        var rich := RichTextLabel.new()
        rich.bbcode_enabled = true
        rich.text = "[b]Box[/b]"
        panel.add_child(rich)
        var rows := {
            "Level 3 · 426 / 450":"等级 3 · 426 / 450",
            "Level 10 · 8 / 1000":"等级 10 · 8 / 1000",
            "Floor 2 / 7 · Map II":"楼层 2 / 7 · 地图 II",
            "Floor 3 / 7 · Map II":"楼层 3 / 7 · 地图 II",
            "Floor 12 / 14 · Map IV":"楼层 12 / 14 · 地图 IV",
            "Deck: up to Legendary":"牌组：最高可达传奇",
            "Deck: up to Common":"牌组：最高可达普通",
            "Deck: up to Rare":"牌组：最高可达稀有",
            "Deck: up to Epic":"牌组：最高可达史诗",
        }
        var controls: Array[Label] = []
        for row in rows:
            var english := Label.new()
            english.text = row
            panel.add_child(english)
            controls.append(english)
            var native := Label.new()
            native.text = rows[row]
            panel.add_child(native)
        var paragraph := preload("res://scripts/run/EventParagraph.gd").new()
        panel.add_child(paragraph)
        var typing := Label.new()
        typing.text = tr("shop.name")
        typing.visible_ratio = 0.25
        panel.add_child(typing)
        var key_label := Label.new()
        key_label.text = "shop.name"
        panel.add_child(key_label)
        for value in [tr("shop.low").format({"what":"GP"}), tr("event.start").format({"item":"Box", "count":3}),
                tr("ui.pile.title").format({"pile":tr("shop.name"), "count":12}), "150G", "25G 10C",
                "商店 · 150G", "羽毛 ×3\n加速 2 → 4", "商店 · 羽毛 2/4"]:
            var label := Label.new()
            label.text = value
            panel.add_child(label)
        var missed := Label.new()
        missed.text = "Unknown English"
        panel.add_child(missed)
        bridge._scan(0)
        check(button.text == " 继续 " and paragraph.content == "恢复" and paragraph.shapes == 1, "direct mappings")
        check(rich.text == "[b]盒子[/b]" and not bridge._ui.has("[b]Gift[/b]"), "rich text markup")
        check(rich.auto_translate_mode == Node.AUTO_TRANSLATE_MODE_INHERIT, "auto-translation mode unchanged")
        for i in controls.size():
            check(controls[i].text == rows.values()[i], "dynamic row " + str(i))
        check(bridge._ui_row("Floor 2 / 7 · Market II") == "" and bridge._ui_row("Deck: up to Unknown") == "", "unknown formats")
        check(typing.visible_ratio == 0.25 and typing.text == "商店", "typewriter untouched")
        check(key_label.text == "shop.name" and key_label.atr(key_label.text) == "商店", "native key preserved")
        if not OS.get_environment("EN_CN_LT_FONT_PATH").is_empty():
            check(typing.has_theme_font_override("font") and button.has_theme_font_override("font"), "font fallback")
            check(key_label.has_theme_font_override("font"), "native key font")
            var font := button.get_theme_font("font")
            check(font is FontVariation and font.base_font == original and font.fallbacks.has(bridge._fallback), "keep base font")
        bridge._scan(300)
        check(bridge._pending.is_empty(), "no sends before handshake")
        button.text = " Resume "
        bridge._receive({"type":"bridge_reset"}, 400)
        bridge._scan(500)
        check(button.text == " 继续 ", "redraw reapplied")
        check(bridge._pending.size() == 1, "only unseen English should be requested")
        for id in bridge._pending.keys():
            var b = bridge._pending[id]
            check(b.source == "Unknown English", "unexpected request: " + b.source)
            bridge._receive({"type":"translation", "id":id, "kind":b.kind, "context":b.context,
                "text":b.source, "translation":"新词"}, 550)
        missed.text = "Unknown English"
        bridge._scan(600)
        check(missed.text == "新词" and bridge._pending.is_empty(), "live redraw")
        local.reload_table()
        bridge._scan(700)
        check(tr("shop.name") == "商店", "settings reload")
        current_scene = null
        panel.free()
    print("snapshot failures=", failures)
    quit(0 if failures == 0 else 1)
