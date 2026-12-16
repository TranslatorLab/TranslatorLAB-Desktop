"""Offline publisher. Supply each reviewed manifest and its local GGUF, never a contributor script."""
import argparse,base64,hashlib,json,runpy,time
from pathlib import Path

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--approved',type=Path,nargs=2,action='append',required=True,metavar=('JSON','GGUF'))
    parser.add_argument('--out',type=Path,required=True)
    args=parser.parse_args()
    publisher=runpy.run_path(str(Path(__file__).with_name('Publish-GitHub.py')))
    models=[]
    for manifest,gguf in args.approved:
        model=json.loads(manifest.read_text('utf-8-sig'))
        if set(model)!={'Id','Revision','Adapter','Author','License','Languages','Bytes','Sha256','Urls'} or model['Adapter']!='hy-mt2-gguf-v1':
            raise ValueError('Invalid v1 manifest')
        with gguf.open('rb') as stream:
            if stream.read(4)!=b'GGUF' or gguf.stat().st_size!=model['Bytes']:raise ValueError('Expected reviewed GGUF')
            stream.seek(0)
            if hashlib.file_digest(stream,'sha256').hexdigest()!=model['Sha256']:raise ValueError('SHA mismatch')
        models.append(model)
    if len({m['Id'] for m in models})!=len(models):raise ValueError('Duplicate model')
    raw=publisher['encode'](dict(Version=1,Serial=int(time.time()),Models=models))
    sig=publisher['sign'](b'TranslatorLAB models v1\n'+raw)
    result=publisher['encode'](dict(Payload=base64.b64encode(raw).decode(),Signature=sig))
    if len(result)>131072:raise ValueError('Oversized catalog')
    with args.out.open('xb') as f:f.write(result)

if __name__=='__main__':main()
