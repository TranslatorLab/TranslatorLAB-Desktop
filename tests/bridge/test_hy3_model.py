"""Verify the default model and profile compatibility without starting a server."""
import hashlib
import importlib.util
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch


offline = Path(__file__).resolve().parents[2] / 'tools' / 'offline'
spec = importlib.util.spec_from_file_location('hy3_model_test', offline / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class Hy3ModelTests(unittest.TestCase):
    def test_pinned_model_matches_distribution(self):
        folder = offline / 'hy-mt3'
        metadata = json.loads((folder / 'PROVENANCE.json').read_text(encoding='utf-8'))
        self.assertEqual(metadata['license'], 'Apache-2.0')
        self.assertEqual(hashlib.sha256((folder / metadata['licenseFile']).read_bytes()).hexdigest(),
                         metadata['licenseSha256'])
        source = (offline.parents[1] / 'src/TranslatorLab.Core/HyModelDownload.cs').read_text('utf-8')
        for key in ('repository', 'revision', 'file', 'bytes', 'sha256'):
            self.assertIn(str(metadata[key]), source)
        with TemporaryDirectory() as temp, patch.object(worker.HyMt, '_start'):
            root = Path(temp)
            self.assertEqual(worker.HyMt(root, 'cpu').weights, root / 'models/hy-mt3' / metadata['file'])
            manual = root / 'models/custom/manual.gguf'
            manual.parent.mkdir(parents=True)
            manual.write_bytes(b'GGUFfixture')
            self.assertEqual(worker.HyMt(root, 'cpu', weights=manual.name).weights, manual)
            with self.assertRaises(ValueError):
                worker.HyMt(root, 'cpu', weights='../manual.gguf')

    def test_game_context_accepts_both_protocol_versions(self):
        entry = dict(previous='', speaker='', terms='', kind='dialogue',
                     following='', related='', utterance='')
        request = dict(prompt_profile='game-context-v2', contexts=[entry])
        for model in ('hy-mt3', 'hy-mt2'):
            self.assertEqual([entry], worker.request_contexts(request, model, 1))
        with self.assertRaises(ValueError):
            worker.request_contexts(request, 'unsupported', 1)
