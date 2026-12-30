"""Rebuild the two embedded Upgrade170 files from unmodified public releases."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import shutil
import tempfile
import zipfile
import zlib

HERE = Path(__file__).resolve().parent
ARCHIVE = "fb5101c1a5de7f5650ad864e6dd12cc105092bfeddd275df16bf8cca8b9c12ab"
ORIGINAL = "1446afd2c82234ec7329ba6bcaa984d1f3ba8d7dc19bc37f65f75944febae0a7"
MAP = "c61386672b2b100f40f11a0ae052e7e32e43db5c0e5b19dcac06dedede3b24fd"
OFFLINE = "64d830799f3b5e841cb6e19f7bacf4cb050fcbd03d926697b53fe7beae36654d"
INDEX = "2543521ce51a45a7b694a004981144d5f5888688a9f388d9d4a5687a70261eea"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def verify(path, expected):
    with path.open("rb") as stream:
        actual = hashlib.file_digest(stream, "sha256").hexdigest()
    require(actual == expected, f"SHA-256 mismatch for {path.name}: {actual}")


def build(archive, original, output):
    # OfflineMap is a signed, separately pinned build input. Never reserialize it.
    source = HERE / "OfflineMap.json"
    verify(source, MAP)
    verify(archive, ARCHIVE)
    verify(original, ORIGINAL)
    plan = json.loads(base64.b64decode(json.loads(source.read_bytes())["Payload"], validate=True))
    rows = plan["Files"]
    require(plan["Version"] == "1.4.170" and len(plan["Retired"]) == 13 and not plan["Edges"],
            "Unexpected offline map")
    files = {"TranslatorLAB/" + row["Path"]: row for row in rows}
    require(len(files) == len(rows) == 686, "Incorrect file list")
    require(files["TranslatorLAB/diagnostics/SHA256SUMS.txt"]["Hash"] == INDEX,
            "Incorrect target release")

    output.mkdir(parents=True, exist_ok=True)
    for n, expected in (("repair.bin", OFFLINE), ("repair.json", MAP)):
        path = output / n
        if path.exists():
            verify(path, expected)  # Never replace a different file, including the input repair.bin.

    with tempfile.TemporaryDirectory(dir=output) as temp:
        target = Path(temp) / "repair.bin"
        with zipfile.ZipFile(archive) as z, target.open("xb") as out:
            require(len(z.infolist()) == len(files) and set(z.namelist()) == set(files),
                    "Unexpected ZIP contents")
            with original.open("rb") as stream:
                shutil.copyfileobj(stream, out)
            prefix = out.tell()
            # Nine files available from the 1.4.132 baseline must also ship for 1.4.131.
            extra = sorted((r for r in rows if not r["Zip"] and r["Offset"] >= prefix),
                           key=lambda r: r["Offset"])
            require(len(extra) == 9, "Incorrect number of extra files")
            for row in extra:
                data = z.read("TranslatorLAB/" + row["Path"])
                require(len(data) == row["Length"] and hashlib.sha256(data).hexdigest() == row["Hash"],
                        "Incorrect ZIP member: " + row["Path"])
                packed = zlib.compress(data, level=6, wbits=-15)
                require(out.tell() == row["Offset"] and len(packed) == row["Size"],
                        f"Compressed range mismatch. Use zlib 1.3.1 (found {zlib.ZLIB_RUNTIME_VERSION}).")
                out.write(packed)
        verify(target, OFFLINE)
        shutil.copyfile(source, Path(temp) / "repair.json")
        for name, expected in (("repair.bin", OFFLINE), ("repair.json", MAP)):
            path = output / name
            if not path.exists():
                (Path(temp) / name).rename(path)
            verify(path, expected)
            print(expected, name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path, help="Official 1.4.170 TranslatorLAB-Windows-x64.zip")
    parser.add_argument("original", type=Path, help="Official 1.4.170 repair.bin")
    parser.add_argument("--output", type=Path, default=HERE / "assets")
    args = parser.parse_args()
    build(args.archive, args.original, args.output)
