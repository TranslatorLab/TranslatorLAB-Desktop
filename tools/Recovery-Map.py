"""Build the signed relay graph and HTTP range table for standard releases."""
import base64, json, re, struct, zipfile, zlib
from pathlib import Path
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec

DOMAIN=b'TranslatorLAB recovery v1\n'
ZIP_SHA='9dc2ffd96a3f387622f16d8668bd34f7dfaac35917035ff9d2b960d6a1fdcedd'

def build(args,out,sign,encode,digest,pub,delta):
    def read(p,domain):
        env=json.loads(p.read_bytes())
        data=base64.b64decode(env['Payload'])
        pub.verify(base64.b64decode(env['Signature']),domain+data,ec.ECDSA(hashes.SHA256()))
        return json.loads(data)

    target,files=delta['inventory'](args.new.resolve())
    index=delta['INDEX']
    edges={}
    def add(edge):
        key=(edge['From'],edge['To'])
        if key in edges and edges[key]!=edge:
            raise ValueError('Conflicting published route')
        edges[key]=edge
    removed={}
    if args.previous_map:
        previous=read(args.previous_map,DOMAIN)
        if tuple(map(int,previous['Version'].split('.')))>=tuple(map(int,target.split('.'))):
            raise ValueError('Previous version must precede target')
        for edge in previous['Edges']:add(edge)
        removed=previous['Retired']
        for f in previous['Files']:
            if f['Path'] not in files:removed.setdefault(f['Path'],[]).append(f['Hash'])
    versions={target:files[index]}
    for old in args.old:
        base,entries=delta['inventory'](old.resolve())
        versions[base]=entries[index]
        for name in entries.keys()-files.keys():
            removed.setdefault(name,[]).append(entries[name])
    for folder in [*args.relay_feed,out]:
        for path in folder.glob('*.*.*.json'):
            if not re.fullmatch(r'\d+\.\d+\.\d+\.json',path.name):continue
            d=read(path,b'')
            if d['To'] not in versions:raise ValueError('Unknown signed destination')
            if path.stem!=d['From'] or d['Index']!=versions.get(path.stem,d['Index']):
                raise ValueError('Wrong source')
            add(dict(From=d['From'],To=d['To'],Index=d['Index'],Next=versions[d['To']],Hash=d['Hash'],Size=d['Size']))
    if args.previous_map and not any(e['Index']==next(f['Hash'] for f in previous['Files'] if f['Path']==index)
                                     and e['To']==target for e in edges.values()):
        raise ValueError('Include previous release as --old for a connected graph')
    archive=args.recovery_base
    if delta['sha'](archive)!=ZIP_SHA:raise ValueError('Use the official v1.4.132 ZIP')
    repair=out/'repair.bin'
    rows=[]
    with archive.open('rb') as raw,zipfile.ZipFile(archive) as z,repair.open('xb') as dst:
        base={i.filename.removeprefix('TranslatorLAB/'):i for i in z.infolist()}
        for name,sha in sorted(files.items()):
            if name.lower().startswith(('library/','resources/dlss5/runtime/')) or name.lower().endswith(('.gguf','.part')):
                raise ValueError('Unmanaged data')
            path=args.new/name
            size=path.stat().st_size
            info=base.get(name)
            reuse=bool(info and info.compress_type==8 and info.file_size==size and digest(z.read(info))==sha)
            if reuse:
                raw.seek(info.header_offset+26)
                n,m=struct.unpack('<HH',raw.read(4))
                start=info.header_offset+30+n+m
                count=info.compress_size
            else:
                data=zlib.compress(path.read_bytes(),6,wbits=-15)
                start=dst.tell()
                count=dst.write(data)
            rows.append(dict(Path=name,Hash=sha,Length=size,Zip=reuse,Offset=start,Size=count))
    removed={n:sorted(set(v)) for n,v in removed.items() if n not in files}
    data=encode(dict(Version=target,Files=rows,Edges=list(edges.values()),Retired=removed))
    manifest=out/'repair.json'
    envelope=encode(dict(Payload=base64.b64encode(data).decode(),Signature=sign(DOMAIN+data)))
    if len(envelope)>4194304:raise ValueError('Recovery map too large')
    manifest.write_bytes(envelope)
    print('Recovery:',len(edges),'routes',len(rows),'files',repair.stat().st_size,'new compressed bytes')
    return [manifest,repair],digest(envelope)
