"""Exercise the production Godot bridge using synthetic tables in a private editor copy."""
import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile


HERE = Path(__file__).resolve().parent
PROFILE = "event-paragraph-v1"
SNAPSHOT = {
    "profile": PROFILE, "locale": "en", "target": "zh-CN",
    "entries": [
        ["shop.name", "Shop", "商店"],
        ["shop.low", "Not enough {what}", "{what}不足"],
        ["event.start", "Start: {item} / {count}", "开始：{item} / {count}"],
        ["log.reward", "got", "获得"],
        ["shop.changed", "Different", "错误"],
        ["shop.missing", "Missing", "错误"],
        ["ui.pile.title", "{pile} ({count})", "错误"],
        ["malformed"], 0, ["shop.changed", "Updated", 1],
    ],
    "fallbacks": [
        ["skill.m12.name", "Feather", "羽毛"],
        ["skill.m12.effect", "Faster", "加速"],
        ["skill.d1.name", "Already present", "错误"],
        ["shop.missing", "Missing", "错误"],
        ["skill.a.b.name", "Invalid", "错误"],
    ],
    "ui": {"Resume": "继续", "Exit": "退出", "[b]Gift[/b]": "礼物", "[b]Box[/b]": "[b]盒子[/b]",
           "Level": "等级", "Floor": "楼层", "Map": "地图", "Deck: up to {rarity}": "牌组：最高可达{rarity}",
           "Common": "普通", "Rare": "稀有", "Epic": "史诗", "Legendary": "传奇"},
    "dialogue": {"Resume": "恢复"},
}

LOCAL_TEXT = """
extends Node
var _added: Array[Translation] = []
func _ready() -> void:
    reload_table()
func reload_table() -> void:
    for table in _added:
        TranslationServer.remove_translation(table)
    _added.clear()
    TranslationServer.set_locale("en")
    var foreign := Translation.new()
    foreign.locale = "fr"
    foreign.add_message("shop.name", "Boutique")
    _added.append(foreign)
    TranslationServer.add_translation(foreign)
    var t := Translation.new()
    t.locale = "en"
    t.add_message("shop.name", "Shop")
    t.add_message("shop.low", "Not enough {what}")
    t.add_message("event.start", "Start: {item} / {count}")
    t.add_message("log.reward", "  got ")
    t.add_message("shop.changed", "Updated")
    t.add_message("skill.d1.name", "Already present")
    t.add_message("ui.pile.title", "{pile} ({count})")
    _added.append(t)
    TranslationServer.add_translation(t)
"""


def run(editor, project, font):
    executable = project / editor.name
    shutil.copyfile(editor, executable)
    shutil.copyfile(HERE.parent.parent / "bridge/godot/LiveBridge.gd", project / "LiveBridge.gd")
    shutil.copyfile(HERE / "godot_snapshot_probe.gd", project / "probe.gd")
    (project / "scripts/run").mkdir(parents=True)
    (project / "scripts/LocalText.gd").write_text(LOCAL_TEXT, encoding="utf8")
    (project / "scripts/run/EventParagraph.gd").write_text(
        'extends Control\nvar content := "Resume"\nvar variation := "Label"\n'
        'var shapes := 0\nfunc _shape() -> void:\n    shapes += 1\n', encoding="utf8")
    (project / "project.godot").write_text(
        'config_version=5\n[autoload]\nLocalText="*res://scripts/LocalText.gd"\n'
        'TranslatorLab="res://LiveBridge.gd"\n', encoding="utf8")
    snapshot = project / "live_translator_text.json"
    snapshot.write_text(json.dumps(SNAPSHOT, ensure_ascii=False), encoding="utf8")
    env = dict(os.environ, APPDATA=str(project), LOCALAPPDATA=str(project),
               TEMP=str(project), TMP=str(project), EN_CN_LT_PORT="65535",
               EN_CN_LT_SOURCE_LANGUAGE="auto", EN_CN_LT_TARGET_LANGUAGE="zh-CN",
               EN_CN_LT_GODOT_PROFILE=PROFILE, EN_CN_LT_FONT_PATH=str(font) if font else "",
               EN_CN_LT_GODOT_FONT_FALLBACK="")
    for case in ("ready", "other-profile", "other-target", "bad-json", "missing", "first-frame"):
        child = dict(env, PROBE_CASE=case)
        command = [str(executable), "--headless", "--no-header"]
        if case == "other-profile":
            child["EN_CN_LT_GODOT_PROFILE"] = ""
        elif case == "other-target":
            child["EN_CN_LT_TARGET_LANGUAGE"] = "ja"
        elif case == "bad-json":
            snapshot.write_text("{", encoding="utf8")
        elif case == "missing":
            snapshot.unlink()
        elif case == "first-frame":
            snapshot.write_text(json.dumps(SNAPSHOT), encoding="utf8")
            shutil.copyfile(HERE / "godot_snapshot_first_frame.gd", project / "first.gd")
            (project / "project.godot").write_text(
                'config_version=5\n[application]\nrun/main_scene="res://first.tscn"\n'
                '[autoload]\nLocalText="*res://scripts/LocalText.gd"\n', encoding="utf8")
            (project / "override.cfg").write_text(
                f'[autoload]\nTranslatorLab="{(project / "LiveBridge.gd").as_posix()}"\n', encoding="utf8")
            (project / "first.tscn").write_text(
                '[gd_scene load_steps=2 format=3]\n'
                '[ext_resource type="Script" path="res://first.gd" id="1"]\n'
                '[node name="First" type="Control"]\nscript = ExtResource("1")\n', encoding="utf8")
        if case != "first-frame":
            command += ["--script", "probe.gd"]
        with socket.socket() as unused_port:
            unused_port.bind(("127.0.0.1", 0))
            child["EN_CN_LT_PORT"] = str(unused_port.getsockname()[1])
            proc = subprocess.run(command, cwd=project, env=child, stdout=subprocess.PIPE,
                                  stderr=subprocess.STDOUT, timeout=15,
                                  creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        output = proc.stdout.decode("utf8")
        if proc.returncode or "failures=0" not in output or "ERROR:" in output:
            raise AssertionError(output)
        print(case, output.strip())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("editor", type=Path)
    parser.add_argument("--font", type=Path, help="Optional installed CJK font for glyph fallback assertions")
    args = parser.parse_args()
    binary = args.editor.resolve(strict=True)
    if not binary.name.startswith("Godot_v") or "_console" in binary.name:
        parser.error("Pass an official standalone editor executable.")
    with tempfile.TemporaryDirectory(prefix="godot-snapshot-") as folder:
        run(binary, Path(folder), args.font.resolve(strict=True) if args.font else None)
