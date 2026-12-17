"""Offline glyph smoke test. Requires fonttools and Pillow, no game or model."""
import argparse
import json
from pathlib import Path
import re
import unicodedata
from functools import lru_cache
from fontTools.ttLib import TTFont
from PIL import ImageFont
from test_native_font_resolver import NativeFontResolverTests, TEMPLATE_SOURCE


@lru_cache(maxsize=32)
def face(path):
    with TTFont(path, fontNumber=0) as font:
        cmap = set(font.getBestCmap())
    return cmap, ImageFont.truetype(path, 48, index=0, layout_engine=ImageFont.Layout.BASIC)


def check(ns, fonts, packs):
    original = ns["font_location"]
    ns["font"] = "fonts/live_translator/NotoSansCJKsc-Regular.otf"
    ns["latin_font"] = "fonts/live_translator/NotoSans-Regular.ttf"
    ns["symbol_font"] = ns["emoji_font"] = None

    def location(name):
        if name and name.startswith("fonts/"):
            return str(fonts / Path(name).name)
        return original(name)

    ns["font_location"] = location
    source = TEMPLATE_SOURCE.with_name("UiPacks.cs").read_text("utf-8")
    choices = re.findall(r'\("([^"]+)","([^"]+)"\)', source.split("];")[0])
    if len(choices) < 39 or choices[0][0] != "system":
        raise ValueError("Incomplete language catalog")
    builtins = {"zh-Hans": "继续游戏读取存档设置返回", "zh-Hant": "繼續遊戲讀取存檔設定返回",
                "en": "Continue Load Save Settings Back"}
    result = {}
    for tag, label in choices[1:]:
        if tag in builtins:
            text = builtins[tag]
        else:
            pack = json.loads((packs / (tag + ".json")).read_text("utf-8-sig"))
            if pack["Language"] != tag or not pack["Text"]:
                raise ValueError("Invalid language pack " + tag)
            text = "".join(pack["Text"].values())
        chars = {ch for ch in label + text if unicodedata.category(ch)[0] in "LMN"}
        missing, empty = [], []
        for ch in sorted(chars):
            code = ord(ch)
            selected = ns["character_font"](code)
            cmap, font = face(location(selected))
            if code not in cmap or ns["installed_has_character"](selected, code) is not True:
                missing.append(code)
            elif font.getmask(ch, mode="L").getbbox() is None:
                empty.append(code)
        result[tag] = dict(tested=len(chars), missing=missing, empty=empty)
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fonts", type=Path)
    parser.add_argument("packs", type=Path)
    args = parser.parse_args()
    fixture = NativeFontResolverTests()
    try:
        fixture.setUp()
        report = check(fixture.namespace, args.fonts, args.packs)
        print(json.dumps(report))
        if any(row["missing"] or row["empty"] for row in report.values()):
            raise SystemExit(1)
    finally:
        fixture.doCleanups()
