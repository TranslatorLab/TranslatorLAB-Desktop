"""Sign only reviewed JSON after running the public language validator separately."""
import argparse, base64, hashlib, json, re, runpy
from pathlib import Path

def build(folder,version):
    publisher=runpy.run_path(str(Path(__file__).with_name('Publish-GitHub.py')))
    if not re.fullmatch(r'1\.[0-9]{1,5}\.[0-9]{1,5}',version):
        raise ValueError(version)
    hashes={}
    for p in sorted(folder.iterdir()):
        if p.name=='languages.json':continue
        if not re.fullmatch(r'(?:[a-z]{2,3}|menus)\.json',p.name) or p.is_symlink():
            raise ValueError(p)
        raw=p.read_bytes()
        pack=json.loads(raw)
        if len(raw)>512*1024 or set(pack)!={'Language','Text'} or pack['Language']!=p.stem or not pack['Text']:
            raise ValueError(p)
        if re.search(r'[A-Za-z]:[\\/]|https?://|github_pat_|ghp_|PRIVATE KEY|@',raw.decode('utf8'),re.I):
            raise ValueError('Review public text')
        hashes[p.stem]=hashlib.sha256(raw).hexdigest()
    if len(hashes)!=36 or 'menus' not in hashes:raise ValueError('Expected all UI packs and menu file')
    raw=publisher['encode'](dict(Version=version,Files=hashes))
    signed=publisher['encode'](dict(Payload=base64.b64encode(raw).decode(),
        Signature=publisher['sign'](b'TranslatorLAB languages v1\n'+raw)))
    (folder/'languages.json').write_bytes(signed)

if __name__=='__main__':
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument('folder',type=Path)
    cli.add_argument('version')
    args=cli.parse_args()
    build(args.folder,args.version)
