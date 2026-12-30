"""Desktop's manual-install boundary. No network, keys or signed output."""
import json
import runpy
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock, Mock, patch
from cryptography.exceptions import InvalidSignature

TOOL = Path(__file__).resolve().parents[2] / 'tools' / 'Publish-GitHub.py'
M = runpy.run_path(str(TOOL))['publish'].__globals__
REPO = 'TranslatorLab/TranslatorLAB-Desktop'


def options(**overrides):
    values = dict(repo=REPO, version='1.4.170', bootstrap=True, draft=False,
                  new=Path('stage'), old=[], history=Path('history.json'),
                  recovery_base=Path('base.zip'), previous_map=None,
                  previous_repo=None, relay_feed=[], out=MagicMock())
    values.update(overrides)
    values['out'].resolve.return_value.is_relative_to.return_value = False
    return SimpleNamespace(**values)


def upgrade(**overrides):
    values = dict(version='1.4.171', bootstrap=False, old=[Path('baseline')],
                  previous_map=Path('previous-repair.json'))
    values.update(overrides)
    return options(**values)


class DesktopFeedTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch('subprocess.run', side_effect=AssertionError('network')))
        self.enterContext(patch.dict(M['delta'], sign=Mock(side_effect=AssertionError('sign')),
                                     publish=Mock(side_effect=AssertionError('delta'))))

    def test_only_exact_desktop_genesis_can_omit_previous_baselines(self):
        self.assertTrue(M['desktop_policy'](options()))
        for field, value in [('repo', 'TranslatorLab/Updates'), ('repo', REPO.lower()),
                             ('repo', 'example/lab'), ('version', '1.4.169'),
                             ('version', '1.4.171'), ('version', '1.4.0170'),
                             ('previous_repo', 'other/TranslatorLAB-Desktop'),
                             ('previous_map', Path('repair.json')), ('old', [Path('old')]),
                             ('relay_feed', [Path('feed')]), ('draft', True),
                             ('bootstrap', False), ('new', None), ('history', None),
                             ('recovery_base', None)]:
            with self.subTest(field=field, value=value), self.assertRaises(ValueError):
                M['publish'](options(**{field: value}))

    def test_desktop_upgrade_always_requires_continuity(self):
        self.assertFalse(M['desktop_policy'](upgrade()))
        for field, value in [('draft', True), ('old', []), ('new', None), ('history', None),
                             ('version', '1.4.170'), ('version', '1.4.169'),
                             ('previous_map', None), ('recovery_base', None)]:
            with self.subTest(field=field), self.assertRaises(ValueError):
                M['publish'](upgrade(**{field: value}))
        self.assertFalse(M['desktop_policy'](options(repo='example/lab', bootstrap=False)))

    def test_no_standalone_desktop_draft(self):
        for repo in (REPO, REPO.lower()):
            with self.assertRaises(ValueError):
                M['draft'](repo, '1.4.171', [])

    def test_initial_release_still_requires_verified_stage_and_recovery(self):
        class RecoveryReached(Exception):
            pass

        args = options()
        with patch.dict(M, reviewed_history=lambda *_: ([], 'reviewed'),
                        standard=MagicMock(return_value=args.version)) as globals_, \
                patch.object(runpy, 'run_path', return_value={
                    'build': MagicMock(side_effect=RecoveryReached)}) as loader:
            with self.assertRaises(RecoveryReached):
                M['publish'](args)
            globals_['standard'].assert_called_once_with(args.new, REPO)
            self.assertEqual(Path(loader.call_args.args[0]).name, 'Recovery-Map.py')
            loader.return_value['build'].assert_called_once()
            self.assertEqual(args.old, [])
            self.assertIsNone(args.previous_map)

    def test_reject_old_baseline_before_delta_creation(self):
        with patch.dict(M, reviewed_history=lambda *_: ([], 'reviewed'),
                        standard=MagicMock(side_effect=['1.4.171', '1.4.169'])), \
                patch.object(Path, 'read_text', return_value='https://github.com/'+REPO+'/'):
            with self.assertRaisesRegex(ValueError, 'signing generation'):
                M['publish'](upgrade())

    def test_invalid_stage_signature_propagates(self):
        root = MagicMock()
        root.is_dir.return_value = True
        item = (root / 'file')
        item.exists.return_value = False
        item.read_text.side_effect = [
            json.dumps(dict(distribution='standard', containsPrivateDlss5Runtime=False, version='1.4.170')),
            'https://github.com/'+REPO+'/']
        with patch.dict(M['verify'], verify=MagicMock(side_effect=InvalidSignature)):
            with self.assertRaises(InvalidSignature):
                M['standard'](root, REPO)


if __name__ == '__main__':
    unittest.main()
