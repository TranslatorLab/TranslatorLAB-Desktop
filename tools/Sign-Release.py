"""Explicit final step on a reviewed standard StageOnly tree, before making deltas."""
import argparse
import json
import runpy
from pathlib import Path
from threading import Event

tools = Path(__file__).parent
check = runpy.run_path(str(tools/'Verify-Release.py'))
delta = runpy.run_path(str(tools/'Publish-Delta.py'))

def seal(root, signer, key):
    layout = json.loads((root/'package-layout.json').read_text('utf-8-sig'))
    if (layout['distribution'] != 'standard' or layout['containsPrivateDlss5Runtime']
            or layout.get('publicReleaseAllowed') is False or (root/'resources/dlss5/runtime').exists()):
        raise ValueError('Cannot sign a private build')
    index, sig = root/check['INDEX'], root/check['SIG']
    if sig.exists() or (root/'Library').exists() or (root/'diagnostics/current-owned-files.json').exists():
        raise ValueError('Expected a fresh unsigned stage')
    entries = {line[66:] for line in index.read_text('utf8').splitlines()}
    for p in root.rglob('*'):
        if p.is_symlink() or getattr(p.lstat(),'st_file_attributes',0) & 1024:
            raise ValueError('Linked entry')
        if p.is_file() and (p.suffix.lower() in {'.pdb','.pem','.key','.pfx','.p12','.save','.sav','.sqlite','.log'}
                            or (p != index and p.relative_to(root).as_posix() not in entries)):
            raise ValueError(p)
    raw = index.read_bytes()
    if not raw.endswith(b'\n') or check['verify'](root,Event(),key):
        raise ValueError('Invalid stage')
    signature = signer(check['DOMAIN']+raw)
    with sig.open('xb') as f:
        f.write(signature)
    try:
        # Last row transports the detached signature through legacy inventory readers.
        index.write_bytes(raw+(delta['sha'](sig)+'  '+check['SIG']+'\n').encode())
        if not check['verify'](root,Event(),key):
            raise ValueError('Verification failed')
    except BaseException:
        index.write_bytes(raw)
        sig.unlink()
        raise

if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stage',type=Path)
    seal(parser.parse_args().stage.resolve(),delta['sign'],check['KEY'])
