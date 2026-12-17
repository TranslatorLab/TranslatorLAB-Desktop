"""Check the shipped JS bridge against the same frames as CreatorRpgMakerTests."""
import itertools
import json
import subprocess
import unittest
from test_rpgmaker_bridge import NODE, ROOT


@unittest.skipUnless(NODE, "Node.js is unavailable")
class NameFrameTests(unittest.TestCase):
    def test_cached_frames_and_stale_message_setters(self):
        for locale, label in (("zh-CN", "守卫"), ("de", "Wache"), ("ru", "Охранник")):
            entries, samples, expected = {}, [], []
            for prefix, suffix, font, lower in itertools.product(
                    ("N", "ND", "NT"), ("", "1", "2", "3", "4", "5", "C", "R"),
                    ("FB", "FI", "FR"), (True, False)):
                code = prefix + suffix
                if lower:
                    code, font = code.lower(), font.lower()
                text = fr"\{code}<\C[2]\{font}Guard \V[1]\C[0]>\{font}Guard!"
                samples.append(dict(kind="dialogue", text=text))
                target = text.replace("Guard", label)
                entries["\x1e".join(("en", locale, "dialogue", text))] = target
                expected.append(target)
            request = dict(samples=samples, entries=entries, targetLanguage=locale)
            run = subprocess.run([NODE, "tests/bridge/rpgmaker_memory_probe.js"], cwd=ROOT,
                                 input=json.dumps(request).encode(), capture_output=True,
                                 check=True, timeout=15)
            trace = json.loads(run.stdout)["trace"]
            self.assertEqual([row["displayed"] for row in trace], expected)
            self.assertTrue(all(row["lateBindingRejected"] for row in trace))

