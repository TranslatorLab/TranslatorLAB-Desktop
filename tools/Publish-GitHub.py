"""Prepare signed GitHub release assets offline. Only --draft uploads. Never publishes."""
import argparse,base64,hashlib,json,re,runpy,subprocess,tempfile,time
from pathlib import Path
from threading import Event
from cryptography.hazmat.primitives import hashes,serialization
from cryptography.hazmat.primitives.asymmetric import ec

TOOLS=Path(__file__).resolve().parent
delta=runpy.run_path(str(TOOLS/'Publish-Delta.py'))
verify=runpy.run_path(str(TOOLS/'Verify-Release.py'))
pub=serialization.load_der_public_key(base64.b64decode(verify['KEY']))
encode=delta['encode']
DESKTOP='TranslatorLab/TranslatorLAB-Desktop'
FIRST_DESKTOP='1.4.170'

def version_number(value):
    if not re.fullmatch(r'[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}',value):
        raise ValueError('Invalid version')
    return tuple(map(int,value.split('.')))

def desktop_policy(args):
    # Desktop hosts the full installer and its feed in a single release.
    # Only the first new-key version can start a graph without a predecessor.
    bootstrap=getattr(args,'bootstrap',False)
    if args.repo.lower()!=DESKTOP.lower():
        if bootstrap:raise ValueError('Bootstrap is reserved for '+DESKTOP)
        return False
    if args.repo!=DESKTOP or args.draft or getattr(args,'previous_repo',None) is not None:
        raise ValueError('Prepare the canonical Desktop feed offline and upload it with the full ZIP')
    if not (args.new and getattr(args,'history',None) and getattr(args,'recovery_base',None)):
        raise ValueError('Desktop requires --new, --history and --recovery-base')
    previous=getattr(args,'previous_map',None)
    if bootstrap:
        if args.version!=FIRST_DESKTOP or args.old or previous or getattr(args,'relay_feed',[]):
            raise ValueError('Only the first Desktop release can bootstrap, without old packages, map or relays')
    elif version_number(args.version)<=version_number(FIRST_DESKTOP) or not args.old or not previous:
        raise ValueError('Desktop upgrades need --old and --previous-map after the first release')
    return bootstrap

def sign(data):
    sig=delta['sign'](data)
    pub.verify(sig,data,ec.ECDSA(hashes.SHA256()))
    return base64.b64encode(sig).decode()

def digest(raw):
    return hashlib.sha256(raw).hexdigest()

def standard(root,repo):
    if not root.is_dir() or any((root/p).exists() for p in ('Library','diagnostics/current-owned-files.json','resources/dlss5/runtime')):
        raise ValueError('Only a clean release stage can be uploaded')
    layout=json.loads((root/'package-layout.json').read_text('utf-8-sig'))
    if layout['distribution']!='standard' or layout['containsPrivateDlss5Runtime'] or layout.get('publicReleaseAllowed') is False:
        raise ValueError('Private builds must stay local')
    if (root/'update-url.txt').read_text('utf-8-sig').strip()!='https://github.com/'+repo+'/':
        raise ValueError('Wrong update channel')
    if not verify['verify'](root,Event()):
        raise ValueError('Unsigned build')
    return layout['version']

def draft(repo,version,files):
    if repo.lower()==DESKTOP.lower():
        raise ValueError('Desktop feed assets must be published together with the full ZIP')
    def gh(*args):
        return subprocess.run(['gh',*args,'--repo','github.com/'+repo],check=True,timeout=900,
                              stdout=subprocess.PIPE,encoding='utf8').stdout
    # Require a public distribution repository, never use the source checkout's remote.
    info=json.loads(subprocess.run(['gh','repo','view','https://github.com/'+repo,'--json','nameWithOwner,visibility'],
                                   check=True,timeout=30,stdout=subprocess.PIPE).stdout)
    if info['nameWithOwner']!=repo or info['visibility']!='PUBLIC':
        raise ValueError('Wrong repository or visibility')
    tag='v'+version
    expected={f.name:digest(f.read_bytes()) for f in files}
    notice=next(f for f in files if f.name=='bulletin.json')
    envelope=json.loads(notice.read_bytes())
    raw=base64.b64decode(envelope['Payload'])
    pub.verify(base64.b64decode(envelope['Signature']),b'TranslatorLAB bulletin v1\n'+raw,ec.ECDSA(hashes.SHA256()))
    bulletin=json.loads(raw)
    if bulletin['Latest']!=version or bulletin['Expires']<=time.time():raise ValueError('Wrong version or expired notice')
    notes=bulletin['Notes']
    if bulletin.get('History'):
        latest=bulletin['History'][0]
        if latest['Version']!=version:raise ValueError('History mismatch')
        notes='\n\n'.join('### '+label+'\n'+'\n'.join('- '+s for s in latest['Text'][language])
                        for language,label in [('zh-Hans','简体中文'),('zh-Hant','繁體中文'),('en','English')])
    gh('release','create',tag,'--draft','--title','TranslatorLAB '+tag,'--notes',notes)
    for i in range(0,len(files),30):
        gh('release','upload',tag,*(str(f) for f in files[i:i+30]))
    with tempfile.TemporaryDirectory(dir=files[0].parent) as tmp:
        gh('release','download',tag,'--dir',tmp)
        if {f.name:digest(f.read_bytes()) for f in Path(tmp).iterdir()}!=expected:
            raise ValueError('Draft verification failed. Do not publish.')
    print('Verified draft only',repo,tag)

def reviewed_history(path,version):
    from datetime import date
    entries=json.loads(path.read_text('utf-8-sig'))
    if not isinstance(entries,list) or not entries:raise ValueError('Invalid release history')
    languages=('zh-Hans','zh-Hant','en')
    for item in entries:
        if set(item)!={'Version','Date','Text'} or set(item['Text'])!=set(languages):
            raise ValueError('Use only the public fields and supported translations')
        date.fromisoformat(item['Date'])
        if not re.fullmatch(r'[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}',item['Version']):raise ValueError('Invalid history version')
        for lines in item['Text'].values():
            if not isinstance(lines,list) or not 1<=len(lines)<=12:raise ValueError('Expected short notes')
            for line in lines:
                if not isinstance(line,str) or not line.strip() or len(line)>240 or re.search(r'[\x00-\x1f]|[A-Za-z]:[\\/]|https?://|github_pat_|ghp_|PRIVATE KEY|@',line):
                    raise ValueError('Only short public plain-text release notes are allowed')
    entries.sort(key=lambda item:(item['Date'],tuple(map(int,item['Version'].split('.')))),reverse=True)
    if entries[0]['Version']!=version or len({e['Version'] for e in entries})!=len(entries):raise ValueError('Review latest version')
    summary='\n\n'.join('\n'.join('• '+line for line in entries[0]['Text'][lang]) for lang in languages)
    return entries[:50],summary

def publish(args):
    if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9-]{0,38}/(?!\.{1,2}$)[A-Za-z0-9_.-]{1,100}',args.repo):
        raise ValueError('Expected OWNER/REPO')
    target=version_number(args.version)
    bootstrap=desktop_policy(args)
    previous=getattr(args,'previous_repo',None)
    if previous and (not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}',previous)
                     or previous.split('/')[1]!=args.repo.split('/')[1]):
        raise ValueError('Expected the previous owner of the same distribution repository')
    history=None
    if args.repo.lower()=='translatorlab/updates' and not getattr(args,'history',None):
        raise ValueError('Use --history tools/Release-History.json for public releases')
    if getattr(args,'history',None):
        history,notes=reviewed_history(args.history,args.version)
    else:
        notes=args.notes.read_text('utf-8-sig').strip()
    if not 1<=len(notes)<=1500 or any(ord(x)<32 and x not in '\n\r\t' for x in notes):raise ValueError('Plain text notice required')
    offers={}
    if not bootstrap and bool(args.new)!=bool(args.old):raise ValueError('Supply both --old and --new')
    if args.new:
        if standard(args.new,args.repo)!=args.version:raise ValueError('Wrong target version')
    out=args.out.resolve()
    if any(out.is_relative_to(r.resolve()) for r in args.old+[args.new] if r):
        raise ValueError('Use a separate output directory')
    out.mkdir(parents=True,exist_ok=False)
    pending=[]
    if args.new:
        for old in args.old:
            old_url=(old/'update-url.txt').read_text('utf-8-sig').strip()
            owner=previous if previous and old_url=='https://github.com/'+previous+'/' else args.repo
            base=standard(old,owner)
            baseline=version_number(base)
            if args.repo==DESKTOP and not version_number(FIRST_DESKTOP)<=baseline<target:
                raise ValueError('Baseline is outside the Desktop signing generation')
            if base in offers:raise ValueError('Duplicate baseline')
            delta['publish'](old.resolve(),args.new.resolve(),out,notes)
            doc=(out/(base+'.json')).read_bytes()
            envelope=json.loads(doc)
            raw=base64.b64decode(envelope['Payload'])
            pub.verify(base64.b64decode(envelope['Signature']),raw,ec.ECDSA(hashes.SHA256()))
            release=json.loads(raw)
            if release['From']!=base or release['To']!=args.version:raise ValueError('Wrong delta')
            packet=out/(release['Hash']+'.delta')
            if packet.stat().st_size>67108864:raise ValueError('Patch exceeds 64 MiB')
            offers[base]=dict(Manifest=digest(doc),Index=release['Index'])
            if digest(packet.read_bytes())!=release['Hash'] or packet.stat().st_size!=release['Size']:
                raise ValueError('Corrupt patch')
            pending.extend([packet,out/(base+'.json')])
    recovery={}
    if getattr(args,'recovery_base',None):
        if not bootstrap and target>(1,4,140) and not args.previous_map:
            raise ValueError('Supply --previous-map from the previous signed release')
        assets,checksum=runpy.run_path(str(TOOLS/'Recovery-Map.py'))['build'](
            args,out,sign,encode,digest,pub,delta)
        pending.extend(assets)
        recovery['Recovery']=checksum
    elif args.new and args.repo.lower()=='translatorlab/updates' and target>=(1,4,140):
        raise ValueError('Supply --recovery-base and retain the previous signed graph')
    now=int(time.time())
    payload=encode(dict(Channel='TranslatorLAB/stable/v1',Serial=now,Expires=now+90*86400,
                        Latest=args.version,Notes=notes,Offers=offers,History=history,**recovery))
    signed=encode(dict(Payload=base64.b64encode(payload).decode(),Signature=sign(b'TranslatorLAB bulletin v1\n'+payload)))
    if len(signed)>65536:raise ValueError('Too many offers')
    notice=out/'bulletin.json'
    notice.write_bytes(signed)
    pending.append(notice)
    print('Local assets',args.repo,args.version,len(pending),sum(f.stat().st_size for f in pending))
    if args.draft:
        if not offers:raise ValueError('Do not replace a release with an empty offer list')
        draft(args.repo,args.version,pending)

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--version',required=True)
    news=parser.add_mutually_exclusive_group(required=True)
    news.add_argument('--notes',type=Path)
    news.add_argument('--history',type=Path)
    parser.add_argument('--recovery-base',type=Path,help='Original public v1.4.132 ZIP')
    parser.add_argument('--previous-map',type=Path,help='Previous signed repair.json')
    parser.add_argument('--relay-feed',type=Path,action='append',default=[])
    parser.add_argument('--old',type=Path,action='append',default=[])
    parser.add_argument('--new',type=Path)
    parser.add_argument('--repo',required=True)
    parser.add_argument('--previous-repo',help='Also accept signed old baselines from the previous repository owner after a username change')
    parser.add_argument('--out',type=Path,required=True)
    parser.add_argument('--bootstrap',action='store_true',help='Initialize the signed Desktop 1.4.170 recovery graph offline')
    parser.add_argument('--draft',action='store_true')
    publish(parser.parse_args())
