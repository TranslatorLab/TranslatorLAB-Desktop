"""Test a language round trip. Input is data only, never parsed as script."""
import json
import sys
from test_standalone_switch import StandaloneSwitchTests


def check(pairs):
    case = StandaloneSwitchTests()
    case.setUp()
    target = "live_translator_schinese"
    case.packs.intersection_update({target})
    case.prefs.language = "german"
    case.install()
    # Engine double for translate_string. Only the action and binding come
    # from the production template. No game or imported ZIP code is run.
    def display(text):
        return pairs.get(text, text) if case.prefs.language == target else text
    if any(display(s) != s for s in pairs):
        raise ValueError()
    case.press()
    translated = sum(display(s) == t for s, t in pairs.items())
    case.press()
    restored = sum(display(s) == s for s in pairs)
    if case.history != [target, "german"] or translated != len(pairs) or restored != len(pairs):
        raise ValueError()
    return restored


if __name__ == "__main__":
    try:
        print(check(json.loads(sys.stdin.buffer.read().decode("utf-8"))))
    except Exception:
        sys.exit(1)
