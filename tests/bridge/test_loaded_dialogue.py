import base64
import os
from pathlib import Path
import tempfile
import types
import unittest
from unittest import mock

from test_bridge_static import load_bridge_class


def node(kind, **attrs):
    obj = type(kind, (), {})()
    obj.filename = "game/test.rpy"
    obj.__dict__.update(attrs)
    return obj


class LoadedDialogueTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        folder = Path(self.tmp.name) / "语言" / "Dialogue"
        folder.mkdir(parents=True)
        self.path = folder / ("20261217-123456-" + "a" * 32 + ".tab")
        self.partial = Path(str(self.path) + ".part")
        self.env, cls = load_bridge_class()
        self.script = types.SimpleNamespace()
        with mock.patch.dict(os.environ, {"EN_CN_LT_DIALOGUE_TAB_UTF8":
                base64.b64encode(str(self.path).encode()).decode()}, clear=True):
            self.bridge = cls()
            self.assertNotIn("EN_CN_LT_DIALOGUE_TAB_UTF8", os.environ)
        self.env["renpy"] = types.SimpleNamespace(game=types.SimpleNamespace(script=self.script))

    def finish(self):
        for i in range(100):
            self.bridge._capture_dialogue_slice()
            if self.bridge._dialogue_job is None:
                return
        self.fail("job did not terminate")

    def test_original_literals_only_with_no_menu_evaluation_and_no_script_details(self):
        translated = node("Say", what="foreign")
        original = node("Say", what="Hello [name]!\nNext\\n\t{b}here{/b}", who="private")
        self.script.all_stmts = [
            original, node("Translate", language=None, block=[original]),
            translated, node("Translate", language="de", block=[translated]),
            node("TranslateSay", language="jp", what="other"),
            node("TranslateSay", language=None, what="Goodbye"),
            node("Say", filename="game/tl/fr/a.rpy", what="excluded"),
            node("Say", filename="renpy/common/script.rpy", what="excluded"),
            node("Python", what="private"), node("Say", what=object()),
            node("Menu", items=[("Save", mock.Mock(side_effect=AssertionError), []),
                                ("Caption", None, None), ("Save", None, [])])]
        self.finish()
        self.assertEqual(self.path.read_text(encoding="utf8").splitlines()[1:], [
            "\t\tHello [name]!\\nNext\\\\n\\t{b}here{/b}\tloaded.rpy\t1",
            "\t\tGoodbye\tloaded.rpy\t2", "\t\tSave\tloaded.rpy\t3", "\t\tCaption\tloaded.rpy\t4"])
        self.assertFalse(self.partial.exists())

    def test_sliced_large_job_hidden_until_complete(self):
        self.script.all_stmts = [node("Say", what="Line " + str(i)) for i in range(2000)]
        self.bridge._capture_dialogue_slice()
        self.assertTrue(self.partial.exists())
        self.assertFalse(self.path.exists())
        self.finish()
        self.assertEqual(len(self.path.read_bytes().splitlines()), 2001)

    def test_fallback_namemap(self):
        self.script.all_stmts = None
        self.script.namemap = {"id": node("Say", what="Welcome")}
        self.finish()
        self.assertIn(b"Welcome", self.path.read_bytes())

    def test_fallback_translates(self):
        self.script.translator = types.SimpleNamespace(default_translates={
            "id": node("Translate", language=None, block=[node("Say", what="Found")])})
        self.finish()
        self.assertIn(b"Found", self.path.read_bytes())

    def test_no_rows_does_not_publish(self):
        self.script.all_stmts = [node("Python", what="not dialogue")]
        self.finish()
        self.assertFalse(self.partial.exists())
        self.assertFalse(self.path.exists())

    def test_collision_preserves_file(self):
        self.path.write_bytes(b"original")
        self.script.all_stmts = [node("Say", what="New")]
        self.finish()
        self.assertFalse(self.partial.exists())
        self.assertEqual(self.path.read_bytes(), b"original")

    def test_abort_removes_partial(self):
        self.script.all_stmts = [node("Say", what="Row")] * 3000
        self.bridge._capture_dialogue_slice()
        self.bridge._dialogue_job.close()
        self.assertFalse(self.partial.exists())
        self.assertFalse(self.path.exists())
