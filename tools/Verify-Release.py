from pathlib import Path
import argparse, base64, hashlib, os, re, stat, sys
from concurrent.futures import ThreadPoolExecutor
from threading import Event

# Obtain this tool and its pinned SPKI independently before trusting any package.
KEY = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAETswn5Z9dA8cREAP5IDk2vRDqU0FMHU3Se7I5PuVInZ7cbTuUIBi/FY2N94210wCVv0k5bMlpLOH+xEPYsqNRAA=="
INDEX = "diagnostics/SHA256SUMS.txt"
SIG = "diagnostics/release.sig"
DOMAIN = b"TranslatorLAB release v1\n"
REQUIRED = {"TranslatorLAB.exe", "app/TranslatorLab.App.exe",
            "app/TranslatorLab.App.dll", "app/TranslatorLab.Core.dll",
            "app/TranslatorLab.Updater.exe", "app/TranslatorLab.Updater.dll",
            "app/Updater.files", "package-layout.json", "NOTICE.txt"}

def safe(root, name):
    parts = name.split("/")
    if parts[0].lower() == "library" or name.startswith("."):
        raise ValueError("unmanaged path")
    p = root
    for part in parts:
        if not part or part.endswith((" ", ".")) or re.search(r'[\\:*?"<>|\x00-\x1f]',part) or Path(part).is_reserved():
            raise ValueError("invalid path")
        p = p / part
        if getattr(p.lstat(), "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT or p.is_symlink():
            raise ValueError("linked path")
    return p

def verify(root, stop, key=KEY):
    index = safe(root, INDEX)
    if index.stat().st_size > 8*1024*1024:
        raise ValueError("index too large")
    raw = index.read_bytes()
    entries, seen = {}, set()
    for line in raw.decode("utf-8").splitlines():
        digest, name = line.split("  ",1)
        if not re.fullmatch("[a-f0-9]{64}",digest) or name.casefold() in seen:
            raise ValueError("bad index")
        entries[name] = digest
        seen.add(name.casefold())
    # Historical signed packages keep their original four entry points.
    previous={name.replace("TranslatorLAB.exe","EnCn.LiveTranslator.exe").replace("TranslatorLab.App.","EnCn.LiveTranslator.App.").replace("TranslatorLab.Core.","EnCn.LiveTranslator.Core.") for name in REQUIRED}
    if not REQUIRED <= entries.keys() and not previous <= entries.keys():
        raise ValueError("missing release entries")
    if "update-url.txt" not in entries and os.path.lexists(root/"update-url.txt"):
        if safe(root,"update-url.txt").stat().st_size:
            raise ValueError("unverified update-url.txt")
    signed = SIG in entries
    if signed:
        from cryptography.hazmat.primitives import serialization, hashes
        from cryptography.hazmat.primitives.asymmetric import ec
        suffix = (entries[SIG]+"  "+SIG+"\n").encode()
        p = safe(root,SIG)
        if not raw.endswith(suffix) or p.stat().st_size > 128:
            raise ValueError("invalid signature record")
        signature = p.read_bytes()
        pub = serialization.load_der_public_key(base64.b64decode(key))
        pub.verify(signature, DOMAIN+raw[:-len(suffix)], ec.ECDSA(hashes.SHA256()))
    elif os.path.lexists(root/SIG):
        raise ValueError("unlisted signature")
    else:
        print("未签名 / UNSIGNED")
    for i,(name,expected) in enumerate(entries.items(),1):
        h = hashlib.sha256()
        with safe(root,name).open("rb") as f:
            while chunk := f.read(4*1024*1024):
                if stop.is_set():
                    raise InterruptedError()
                h.update(chunk)
                if sys.stdout.isatty():
                    print(f"\r{i}/{len(entries)} {name[:50]:50} {f.tell()//1048576} MiB",end="",flush=True)
        if h.hexdigest()!=expected:
            raise ValueError(name)
    print("\n",len(entries),"listed files")
    return signed

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Offline verification of listed files. Ctrl+C cancels.")
    parser.add_argument("root",type=Path)
    args = parser.parse_args()
    stop = Event()
    with ThreadPoolExecutor(1) as pool:
        try:
            signed = pool.submit(verify,args.root.resolve(),stop).result()
            print("官方发行签名已核验 / OFFICIAL SIGNATURE VERIFIED" if signed else "仅文件一致 / CONSISTENCY ONLY")
            sys.exit(0 if signed else 2)
        except KeyboardInterrupt:
            stop.set()
            sys.exit(130)
        except Exception as error:
            print("\n核验失败 / FAILED",type(error).__name__,error,"https://ko-fi.com/translatorlab")
            sys.exit(1)
