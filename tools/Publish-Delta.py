"""Create a signed, direct upgrade from two clean Windows release stages."""
import re
import argparse, base64, gzip, hashlib, json, os, struct, tempfile
from pathlib import Path
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec

INDEX = "diagnostics/SHA256SUMS.txt"
BLOCK = 8192

# Boundaries resynchronize after insertions in bundled EXEs and embedded archives.
# Keep every instruction <= 8 KiB so the client needs just one fixed size buffer.
anchor=re.compile(rb'[\x19\x47\x9b\xd3][\x31\x62\xa6\xf8]')
small_anchor=re.compile(rb'[\x00\x12\x19\x47\x54\x82\x9b\xd3][\x00\x23\x31\x62\x79\xa6\xc6\xf8]')
def chunks(path):
    small=path.stat().st_size<8*1024*1024
    pattern=small_anchor if small else anchor
    minimum=256 if small else 1024
    with path.open('rb') as stream:
        start=0
        tail=b''
        while True:
            chunk=stream.read(1024*1024)
            data=tail+chunk
            pos=0
            while len(data)-pos>=BLOCK or (not chunk and pos<len(data)):
                m=pattern.search(data,pos+minimum,pos+BLOCK)
                end=m.end() if m else min(pos+BLOCK,len(data))
                yield start,data[pos:end]
                start+=end-pos
                pos=end
            if not chunk:return
            tail=data[pos:]

def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream,'sha256').hexdigest()

def inventory(root):
    result = {}
    if (root/'Library').exists() or (root/'diagnostics/current-owned-files.json').exists():
        raise ValueError('Use a clean stage, never an installed copy')
    for line in (root/INDEX).read_text('utf-8-sig').splitlines():
        digest,name = line.split('  ',1)
        p = root/name
        if not p.resolve().is_relative_to(root) or name.lower().startswith(('library/', '.')) or sha(p)!=digest:
            raise ValueError(name)
        result[name]=digest
    result[INDEX]=sha(root/INDEX)
    return json.loads((root/'package-layout.json').read_text('utf-8-sig'))['version'],result

def encode(obj):
    return json.dumps(obj,ensure_ascii=False,separators=(',',':')).encode()

def sign(data):
    key=serialization.load_pem_private_key((Path(os.environ['LOCALAPPDATA'])/'TranslatorLAB-Publisher/release.pem').read_bytes(),None)
    return key.sign(data,ec.ECDSA(hashes.SHA256()))

def publish(old,new,out,notes):
    if any(out.is_relative_to(p) for p in (old,new)): raise ValueError('Separate feed directory required')
    base,a=inventory(old)
    target,b=inventory(new)
    if tuple(map(int,base.split('.')))>=tuple(map(int,target.split('.'))): raise ValueError('Not an upgrade')
    changes=[dict(Path=n,Old=a.get(n),New=b.get(n),Length=(new/n).stat().st_size if n in b else 0)
             for n in sorted(a.keys()|b.keys()) if a.get(n)!=b.get(n)]
    out.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out) as tmp:
        file=Path(tmp)/'payload'
        with gzip.open(file,'wb',compresslevel=9) as stream:
            header=encode(changes)
            stream.write(struct.pack('<i',len(header))+header)
            for item in changes:
                if not item['New']: continue
                n=item['Path']
                # A negative length copies an existing block at a different offset.
                blocks={}
                if item['Old']:
                    for offset,part in chunks(old/n):
                        blocks.setdefault(hashlib.sha256(part).digest(),offset)
                for _,part in chunks(new/n):
                    pos=blocks.get(hashlib.sha256(part).digest())
                    if pos is None: stream.write(struct.pack('<i',len(part))+part)
                    else: stream.write(struct.pack('<iq',-len(part),pos))
        digest=sha(file)
        data=encode(dict(From=base,To=target,Index=a[INDEX],Hash=digest,Size=file.stat().st_size,Notes=notes))
        sig=sign(data)
        manifest=encode(dict(Payload=base64.b64encode(data).decode(),Signature=base64.b64encode(sig).decode()))
        if len(manifest)>65536: raise ValueError('Notes too large')
        file.replace(out/(digest+'.delta'))
        temp=Path(tmp)/'manifest'
        temp.write_bytes(manifest)
        temp.replace(out/(base+'.json'))
        print(base,'->',target,digest,(out/(digest+'.delta')).stat().st_size,'bytes',len(changes),'changed files')

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    for arg in ('old','new','out'): parser.add_argument(arg,type=Path)
    parser.add_argument('--notes',default='')
    args=parser.parse_args()
    # Never authorize a private runtime for public updates. A legacy baseline
    # may predate inventory signatures, but every new public target needs one.
    import runpy
    from threading import Event
    for root in (args.old,args.new):
        layout=json.loads((root/'package-layout.json').read_text('utf-8-sig'))
        if (layout.get('distribution')!='standard' or layout.get('containsPrivateDlss5Runtime')
                or (root/'resources/dlss5/runtime').exists() or layout.get('publicReleaseAllowed') is False):
            parser.error('Only reviewed standard stages can be signed')
    verifier=runpy.run_path(str(Path(__file__).with_name('Verify-Release.py')))
    if not verifier['verify'](args.new.resolve(),Event()):
        parser.error('Sign the release inventory first')
    publish(args.old.resolve(),args.new.resolve(),args.out.resolve(),args.notes)
