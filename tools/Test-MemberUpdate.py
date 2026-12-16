"""Exercise the old standard client's update protocol on an isolated copy. Never uploads."""
import argparse, hashlib, json, runpy, shutil, subprocess, tempfile
from pathlib import Path
from threading import Event

tools=Path(__file__).resolve().parent
verify=runpy.run_path(str(tools/'Verify-Release.py'))
index=verify['INDEX']

def validate(root):
    if not verify['verify'](root,Event()):
        raise ValueError('Unsigned release')
    layout=json.loads((root/'package-layout.json').read_text('utf-8-sig'))
    if layout['distribution']!='standard' or layout['containsPrivateDlss5Runtime']:
        raise ValueError('Not a standard release')
    return layout['version']

def run(old,new,assets,redirect=False):
    base,target=validate(old),validate(new)
    with tempfile.TemporaryDirectory(prefix='member-',dir=tools.parents[1]/'work') as folder:
        sandbox=Path(folder)
        probe=sandbox/'probe'
        probe.mkdir()
        copy=sandbox/'copy'
        # Never import settings, user translations, custom models, or arbitrary unlisted files.
        names=[line[66:] for line in (old/index).read_text('utf8').splitlines()]
        for name in names+[index]:
            source=verify['safe'](old,name)
            dest=copy/name
            dest.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(source,dest)
        validate(copy)
        shutil.copyfile(tools/'MemberUpdateProbe.csproj.template',probe/'test.csproj')
        shutil.copyfile(tools/'MemberUpdateProbe.cs',probe/'Program.cs')
        subprocess.run(['dotnet','run','-c','Release','--project',probe,'--',copy,
                        assets.resolve() if assets else 'online',base,target,
                        (new/'update-url.txt').read_text('utf-8-sig').strip() if redirect else ''],check=True,timeout=240)
        if validate(copy)!=target or (copy/index).read_bytes()!=(new/index).read_bytes():
            raise ValueError('Target did not match the signed release')
        print('Verified',base,'->',target,hashlib.sha256((copy/index).read_bytes()).hexdigest())

if __name__=='__main__':
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument('old',type=Path)
    cli.add_argument('new',type=Path)
    source=cli.add_mutually_exclusive_group(required=True)
    source.add_argument('--assets',type=Path)
    source.add_argument('--online',action='store_true')
    cli.add_argument('--use-new-address',action='store_true',help='Test a username migration via the verified target feed, not normal old-client discovery')
    args=cli.parse_args()
    run(args.old.resolve(),args.new.resolve(),args.assets,args.use_new_address)
