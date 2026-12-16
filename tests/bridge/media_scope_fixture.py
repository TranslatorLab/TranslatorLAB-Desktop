"""Expose media implementation bodies for existing isolated unit fixtures.

The complete production hide entry point is tested separately with distinct
Store globals and hide locals, including delayed callbacks.
"""
from pathlib import Path


def media_fixture_source(path):
    text = Path(path).read_text(encoding="utf-8-sig")
    name = "_en_cn_" + Path(path).stem + "_initialize"
    marker = "    def " + name + "():\n"
    if marker not in text:
        return text
    prefix, body = text.split(marker, 1)
    body = body.split("\n    _en_cn_scope_globals =", 1)[0]
    body = "".join(line[4:] if line.startswith("    ") else line
                   for line in body.splitlines(True))
    init = next(line for line in prefix.splitlines()
                if line.startswith("init ") and line.endswith(" python hide:"))
    return init + "\n" + body
