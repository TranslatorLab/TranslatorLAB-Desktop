"""Opt-in, read-only game AST simulation. Never imports or executes game code.

Archive/pickle globals are replaced with inert containers. Only the translator's
actual bridge class is executed, in the same stub environment as its unit tests.
Reports record seeded samples, source hashes, bounds, and unresolved frontiers.
"""
import argparse
import collections
import hashlib
import io
import json
import os
import pickle
import random
import re
import struct
import sys
import time
import types
import textwrap
import zlib
from pathlib import Path
from unittest import mock

BRIDGE = Path(__file__).resolve().parents[2] / "bridge" / "renpy8" / "bridge.rpy"


def load_bridge_class():
    contents = BRIDGE.read_text(encoding="utf-8-sig")
    if not contents.startswith("init 999 python hide:"):
        raise ValueError("Unexpected translator bridge format")
    namespace = {}
    with mock.patch.dict(os.environ, {}, clear=True):
        exec(compile(textwrap.dedent(contents.split("\n", 1)[1]), str(BRIDGE), "exec"), namespace)
    return namespace, namespace["_EnCnLiveTranslatorBridge"]


class Inert:
    def __new__(cls, *args, **kwargs):
        value = object.__new__(cls)
        value.args = args
        return value

    def __init__(self, *args, **kwargs):
        pass

    @property
    def name(self):
        # Newer cslots-backed Node.name exposes the serialized _name field.
        return self.__dict__.get("name", self.__dict__.get("_name"))

    @name.setter
    def name(self, value):
        self.__dict__["name"] = value

    def __setstate__(self, state):
        if type(self).__name__ == "PyCode" and isinstance(state, tuple) and 4 <= len(state) <= 7:
            self.source, self.location, self.mode = state[1:4]
        elif isinstance(state, dict):
            self.__dict__.update(state)
        elif isinstance(state, tuple):
            for part in state:
                if isinstance(part, dict):
                    self.__dict__.update(part)


class Expr(str):
    def __new__(cls, value="", *args):
        return str.__new__(cls, value)

    def __setstate__(self, state):
        if isinstance(state, dict):
            self.__dict__.update(state)


CLASSES = {}


def reconstruct(cls, base, state):
    if not isinstance(cls, type) or not issubclass(cls, (Inert, Expr, list, dict, set)):
        raise ValueError("Unsafe reconstruction")
    return cls.__new__(cls)


class Reader(pickle.Unpickler):
    def find_class(self, module, name):
        if module in ("builtins", "__builtin__") and name in ("set", "frozenset", "str", "bytes", "int", "list", "dict", "tuple", "object"):
            return {"set": set, "frozenset": frozenset, "str": str, "bytes": bytes,
                    "int": int, "list": list, "dict": dict, "tuple": tuple, "object": object}[name]
        if module == "collections" and name in ("defaultdict", "OrderedDict"):
            return getattr(collections, name)
        if module in ("copyreg", "copy_reg") and name == "_reconstructor":
            return reconstruct
        if module.startswith(("renpy.", "store", "_ast")):
            key = (module, name)
            if key not in CLASSES:
                base = (Expr if name == "PyExpr" else list if name in ("RevertableList", "__list__")
                        else dict if name in ("RevertableDict", "__dict__")
                        else set if name == "RevertableSet" else Inert)
                CLASSES[key] = type(name, (base,), {"__module__": module})
            return CLASSES[key]
        raise ValueError("Blocked pickle global " + module + "." + name)


def unpack(data):
    return Reader(io.BytesIO(data), encoding="utf-8", errors="replace").load()


def inflate(data):
    decoder = zlib.decompressobj()
    result = decoder.decompress(data, 128 * 1024 * 1024 + 1)
    if len(result) > 128 * 1024 * 1024 or not decoder.eof:
        raise ValueError("Compressed script exceeds bound")
    return result


def original_script(name):
    parts = name.replace("\\", "/").lower().split("/")
    return name.lower().endswith(".rpyc") and not any(p in ("tl", "cache", "saves") for p in parts) and not parts[-1].startswith("zz_live_translator")


def scripts(root):
    # Loose files override archives, as they do in the engine. Ignore all assets.
    selected = {p.relative_to(root).as_posix(): ("file", p) for p in sorted(root.rglob("*.rpyc")) if original_script(p.relative_to(root).as_posix())}
    archives = {}
    for path in sorted(root.glob("*.rpa"), reverse=True):
        with path.open("rb") as stream:
            header = stream.readline(256).split()
            if not header or header[0] not in (b"RPA-3.0", b"RPA-2.0"):
                raise ValueError("Unsupported archive header: " + path.name)
            offset = int(header[1], 16)
            key = int(header[2], 16) if header[0] == b"RPA-3.0" else 0
            if not 0 <= offset < path.stat().st_size:
                raise ValueError("Archive index offset")
            stream.seek(offset)
            index = unpack(inflate(stream.read(32 * 1024 * 1024)))
            if not isinstance(index, dict):
                raise ValueError("Archive index is not a dictionary")
            archives[path] = key
            for name, records in index.items():
                if isinstance(name, bytes): name = name.decode("utf-8")
                if original_script(name) and name not in selected:
                    selected[name] = ("archive", path, records)
    for name, source in sorted(selected.items()):
        if source[0] == "file":
            if source[1].stat().st_size > 64 * 1024 * 1024: raise ValueError("Script file bound")
            data = source[1].read_bytes()
        else:
            chunks = []
            with source[1].open("rb") as stream:
                for record in source[2]:
                    offset, length = record[0] ^ archives[source[1]], record[1] ^ archives[source[1]]
                    if not 0 <= length <= 64 * 1024 * 1024 or not 0 <= offset <= source[1].stat().st_size - length:
                        raise ValueError("Archive member bounds")
                    prefix = record[2] if len(record) > 2 else b""
                    if isinstance(prefix, str): prefix = prefix.encode("latin1")
                    stream.seek(offset)
                    chunks.append(prefix + stream.read(length))
            data = b"".join(chunks)
        digest = hashlib.sha256(data).hexdigest()
        if data.startswith(b"RENPY RPC2"):
            for pos in range(10, min(len(data), 1024), 12):
                slot, start, size = struct.unpack_from("<III", data, pos)
                if slot == 0: raise ValueError("Missing AST slot")
                if slot == 1:
                    if start + size > len(data): raise ValueError("AST slot bounds")
                    data = data[start:start + size]
                    break
        result = unpack(inflate(data))
        if not isinstance(result, tuple) or len(result) != 2 or not isinstance(result[1], list):
            raise ValueError("Unexpected compiled AST root " + name)
        yield name, digest, result[1]


def chain(block, following, nodes, seen):
    # Ren'Py chains blocks when loading, after unpickling. Reconstruct only those
    # structural links here; never run init, execute, predict, or user callbacks.
    for index, node in enumerate(block):
        if id(node) in seen: continue
        seen.add(id(node)); nodes.append(node)
        after = block[index + 1] if index + 1 < len(block) else following
        kind = type(node).__name__
        node.next = None if kind in ("Jump", "Return") else after
        child = getattr(node, "block", None)
        if isinstance(child, list):
            end = node if kind == "While" else None if kind in ("Init", "TranslateBlock", "TranslateEarlyBlock") else after
            chain(child, end, nodes, seen)
            if kind in ("Label", "Translate") and child: node.next = child[0]
        if kind == "If":
            for condition, branch in node.entries: chain(branch, after, nodes, seen)
        if kind == "Menu":
            for caption, condition, branch in node.items:
                if branch: chain(branch, after, nodes, seen)
        if kind == "UserStatement":
            child = getattr(node, "code_block", None)
            if isinstance(child, list): chain(child, after, nodes, seen)
            for sub in getattr(node, "subparses", ()) or ():
                child = getattr(sub, "block", None)
                if isinstance(child, list): chain(child, after, nodes, seen)


def simulate(game, count, seed):
    root = Path(game["executablePath"]).parent
    if not root.is_dir(): return {"game": game["displayName"], "root": str(root), "status": "unavailable"}
    if not (root / "renpy").is_dir(): return {"game": game["displayName"], "root": str(root), "status": "other-engine", "engine": game.get("engineHint", "unknown")}
    began = time.monotonic()
    nodes, seen, hashes = [], set(), []
    for name, digest, block in scripts(root / "game"):
        hashes.append({"file": name, "sha256": digest})
        chain(block, None, nodes, seen)
    # Engines assign names to unnamed compiled nodes during load. Use stable
    # fixture names in lieu of the engine's timestamp, preserving existing names.
    for index, node in enumerate(nodes):
        if node.name is None: node.name = (getattr(node, "filename", ""), 0, index)
    labels = {n.name: n for n in nodes if getattr(n, "name", None) is not None}
    class Script:
        def lookup_or_none(self, name): return labels.get(name)
    namespace, bridge_type = load_bridge_class()
    namespace["renpy"] = types.SimpleNamespace(game=types.SimpleNamespace(script=Script(), preferences=types.SimpleNamespace(language=None)),
        config=types.SimpleNamespace(narrator_menu=False), store=types.SimpleNamespace())
    bridge = bridge_type(); bridge.directory_mode = True
    candidates = [n for n in nodes if type(n).__name__ in ("Say", "TranslateSay") and isinstance(getattr(n, "what", None), str)
                  and getattr(n, "language", None) is None and getattr(n, "what", "").strip()]
    candidates.sort(key=lambda n: (str(getattr(n, "filename", "")), getattr(n, "linenumber", 0), repr(getattr(n, "name", None))))
    rng = random.Random(seed + int(hashlib.sha256(game["displayName"].encode()).hexdigest()[:12], 16))
    samples = rng.sample(candidates, min(count, len(candidates)))
    rows = []
    original = bridge._route_prediction_edges
    frontiers = []
    def traced(node, *args):
        result = original(node, *args)
        if result[1]:
            code = getattr(getattr(node, "code", None), "source", None)
            frontiers.append({"kind": type(node).__name__, "reason": result[1], "file": getattr(node, "filename", ""),
                "line": getattr(node, "linenumber", 0), "statement": str(getattr(node, "line", code or ""))[:1200],
                "target": str(getattr(node, "target", getattr(node, "label", ""))),
                "parsed": repr(getattr(node, "parsed", None))[:1200]})
        return result
    bridge._route_prediction_edges = traced
    for node in samples:
        frontiers.clear(); started = time.monotonic()
        try:
            entries, truncated, reason = bridge._collect_route_prediction(node)
            ids = [e["node_id"] for e in entries]
            if len(entries) > 33 or len(set(ids)) != len(ids): raise AssertionError("Prediction bound/duplicate identities")
            candidates_count = sum(e.get("confidence") == "candidate" for e in entries)
            if candidates_count > 6: raise AssertionError("Speculative text budget")
            rows.append({"anchor": bridge._node_id(node), "count": len(entries), "reason": reason, "truncated": truncated,
                "staticCount": len(entries) - candidates_count, "candidateCount": candidates_count,
                "milliseconds": round((time.monotonic()-started)*1000, 2), "frontiers": list(frontiers)[:12],
                "predictedNodes": ids, "error": None})
        except Exception as error:
            rows.append({"anchor": bridge._node_id(node), "error": type(error).__name__ + ": " + str(error)})
    return {"game": game["displayName"], "root": str(root), "status": "simulated", "nodes": len(nodes),
        "dialogueCandidates": len(candidates), "scripts": hashes, "samples": rows,
        "positiveSamples": sum(r.get("count", 0) > 0 for r in rows), "errors": sum(r["error"] is not None for r in rows),
        "seconds": round(time.monotonic()-began, 2)}


def discover(root):
    result = []
    for directory, directories, files in os.walk(root, followlinks=False):
        directories[:] = sorted(d for d in directories if not Path(directory, d).is_symlink()
            and d.lower() not in ("lib", "renpy", "node_modules", "monobleedingedge", "liveTranslatordata".lower(), "saves", "cache"))
        path = Path(directory)
        executables = sorted((path / name for name in files if name.lower().endswith(".exe")
            and not name.lower().startswith(("unitycrash", "unins", "notification_helper", "crashpad", "chromedriver", "config.", "dxwebsetup", "vcredist"))),
            key=lambda item: (item.stem.endswith("-32"), item.name.lower()))
        if not executables: continue
        if (path / "renpy").is_dir() and (path / "game").is_dir(): engine = "RenPy"
        elif any((path / name / "Managed").is_dir() for name in directories if name.endswith("_Data")): engine = "UnityMono"
        elif any((path / part / "js").is_dir() and (path / part / "data").is_dir() for part in ("", "www")): engine = "RPGMaker"
        else: engine = "unknown"
        result.append({"displayName": executables[0].stem, "executablePath": str(executables[0]),
            "engineHint": engine, "executables": [str(item) for item in executables]})
        if engine != "unknown": directories[:] = []
    return result


def main():
    global BRIDGE
    parser = argparse.ArgumentParser()
    parser.add_argument("--projects")
    parser.add_argument("--root")
    parser.add_argument("--bridge")
    parser.add_argument("--output", required=True)
    parser.add_argument("--seed", type=int, default=20260916)
    parser.add_argument("--count", type=int, default=10)
    parser.add_argument("--game", action="append")
    args = parser.parse_args()
    if args.bridge: BRIDGE = Path(args.bridge)
    games = discover(args.root) if args.root else []
    if args.projects:
        existing = {str(Path(g["executablePath"]).parent).lower() for g in games}
        games.extend(g for g in json.loads(Path(args.projects).read_text(encoding="utf-8-sig"))["projects"]
            if str(Path(g["executablePath"]).parent).lower() not in existing)
    if not games: parser.error("Provide --root or --projects with available games")
    if args.game: games = [g for g in games if g["displayName"] in args.game]
    report = {"seed": args.seed, "requestedSamplesPerGame": args.count, "bridgeSha256": hashlib.sha256(BRIDGE.read_bytes()).hexdigest(),
        "gameCodeExecuted": False, "gamesLaunched": False, "apiRequests": False, "games": []}
    path = Path(args.output); path.parent.mkdir(parents=True, exist_ok=True)
    path.with_suffix(".inventory.json").write_text(json.dumps({"projects": games}, ensure_ascii=False, indent=2), encoding="utf-8")
    for game in games:
        try: result = simulate(game, args.count, args.seed)
        except Exception as error: result = {"game": game["displayName"], "status": "load-error", "error": type(error).__name__ + ": " + str(error)}
        report["games"].append(result)
        path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps({k: v for k, v in result.items() if k not in ("scripts", "samples")}, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
