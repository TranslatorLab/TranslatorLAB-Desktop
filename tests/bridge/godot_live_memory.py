"""Run only our synthetic controls with an official Godot editor executable, never a game."""
import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
SOURCE = HERE.parent.parent


def exchange(server, process):
    requests = set()
    applied = set()
    translations = {"Welcome": ("dialogue", "欢迎"), "Continue": ("menu", "继续"),
                    "[b]Hello[/b]": ("ui", "[b]你好[/b]")}
    client, _ = server.accept()
    with client, client.makefile("rb") as reader:
        client.settimeout(12)
        while raw := reader.readline(131072):
            message = json.loads(raw)
            kind = message["type"]
            if kind == "bridge_hello":
                assert message["pid"] == process.pid
                client.sendall(b'{"type":"bridge_reset"}\n')
            elif kind == "lookup":
                text = message["text"]
                role, value = translations.pop(text)
                assert message["kind"] == role
                requests.add(message["id"])
                message.update(type="translation", translation=value)
                client.sendall((json.dumps(message, ensure_ascii=False)+"\n").encode())
            elif kind == "translation_applied":
                assert message["status"] == "applied"
                applied.add(message["id"])
    assert not translations and len(requests) == 3 and requests == applied


def run(engine, folder):
    for source in (SOURCE/"bridge/godot/LiveBridge.gd", HERE/"godot_live_probe.gd",
                   HERE/"godot_loopback_probe.gd"):
        shutil.copyfile(source, folder/source.name)
    (folder/"project.godot").write_text('config_version=5\n[autoload]\nEnCnLiveTranslator="res://LiveBridge.gd"\n', encoding="utf8")
    with socket.socket() as server:
        server.bind(("127.0.0.1", 0))
        server.listen(1)
        server.settimeout(12)
        env = dict(os.environ, APPDATA=str(folder), LOCALAPPDATA=str(folder),
                   TEMP=str(folder), TMP=str(folder), EN_CN_LT_PORT=str(server.getsockname()[1]))
        env.pop("EN_CN_LT_GODOT_PROFILE", None)
        for script, marker in [("godot_live_probe.gd", "live failures=0"),
                               ("godot_loopback_probe.gd", "wire: all translated")]:
            with (folder/"result.log").open("wb") as output:
                proc = subprocess.Popen([str(engine), "--headless", "--no-header", "--script", script],
                                        cwd=folder, env=env, stdout=output, stderr=subprocess.STDOUT,
                                        creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
                try:
                    if script == "godot_loopback_probe.gd":
                        exchange(server, proc)
                    proc.wait(timeout=15)
                finally:
                    if proc.poll() is None:
                        proc.kill()
                        proc.wait()
            result = (folder/"result.log").read_text(encoding="utf8")
            assert proc.returncode == 0 and marker in result and "ERROR:" not in result, result
            print(marker)


if __name__ == "__main__":
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("editor", type=Path, help="Official standalone Godot editor binary, not its console wrapper")
    editor = args.parse_args().editor.resolve(strict=True)
    if not __debug__ or not editor.name.startswith("Godot_v") or "_console" in editor.name:
        args.error("Use Python assertions and the official Godot editor executable.")
    with tempfile.TemporaryDirectory(prefix="godot-controls-") as temp:
        run(editor, Path(temp))
