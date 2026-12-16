"""Exercise only an isolated launcher + harmless native GUI stub, never the app."""
import argparse
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import time


def read_report(path):
    data = path.read_bytes()
    magic, pid, count = struct.unpack_from('<III', data)
    assert magic == 0x314C5445
    offset = 12

    def read_string():
        nonlocal offset
        size, = struct.unpack_from('<I', data, offset)
        offset += 4
        value = data[offset:offset + size * 2].decode('utf-16-le')
        offset += size * 2
        return value

    cwd, executable, raw_tail = read_string(), read_string(), read_string()
    argv = [read_string() for _ in range(count)]
    assert offset == len(data)
    return {'pid': pid, 'cwd': cwd, 'executable': executable, 'rawTail': raw_tail, 'argv': argv}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--launcher', required=True, type=Path)
    parser.add_argument('--stub', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--objdump', required=True, type=Path)
    options = parser.parse_args()
    root = options.output.resolve() / ('中文 空格 & 原生启动器 ' + str(time.time_ns()))
    app = root / 'app'
    app.mkdir(parents=True)
    launcher = root / 'EnCn.LiveTranslator.exe'
    target = app / 'EnCn.LiveTranslator.App.exe'
    shutil.copy2(options.launcher, launcher)
    shutil.copy2(options.stub, target)
    unrelated_cwd = root / '另一个工作目录'
    unrelated_cwd.mkdir()
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    kernel.WaitForSingleObject.restype = wintypes.DWORD
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    cases = [
        ('empty', []),
        ('preview-unicode', ['--ui-preview', '--ui-snapshot', r'C:\测试 图片\输出目录', '🎮繁體中文']),
        ('quoting', ['', ' ', 'quoted"word', '"', '\\', 'trailing\\', 'two words\\', 'before\\"after', '\\\\"\\\\', 'tab\tvalue']),
        ('literal-shell-characters', ['&', '|', '<', '>', '^', '%PATH%', '!TEMP!', '$(Write-Output bad)', '`whoami`', ';echo nope']),
        ('large-unicode-argument', ['a中' * 6000, '--last', '尾部\\']),
    ]
    results = []
    for index, (name, arguments) in enumerate(cases):
        report_path = root / (name + '.bin')
        environment = os.environ.copy()
        environment['EN_CN_LAUNCHER_TEST_REPORT'] = str(report_path)
        environment['EN_CN_LAUNCHER_TEST_DELAY_MS'] = '2500' if index == 0 else '0'
        start = time.monotonic()
        process = subprocess.Popen([str(launcher), *arguments], cwd=unrelated_cwd, env=environment)
        assert process.wait(timeout=2) == 0, name
        launch_seconds = time.monotonic() - start
        limit = time.monotonic() + 5
        while time.monotonic() < limit:
            try:
                report = read_report(report_path)
                break
            except (FileNotFoundError, PermissionError, struct.error, AssertionError):
                time.sleep(0.02)
        else:
            raise AssertionError('Stub did not write a complete report: ' + name)
        assert Path(report['cwd']).resolve() == app.resolve(), report['cwd']
        assert Path(report['executable']).resolve() == target.resolve(), report['executable']
        assert Path(report['argv'][0]).resolve() == target.resolve(), report['argv'][0]
        assert report['argv'][1:] == arguments, name
        assert report['rawTail'] == subprocess.list2cmdline(arguments), name
        child_alive_after_launcher_exit = None
        if index == 0:
            child = kernel.OpenProcess(0x00100000, False, report['pid'])
            assert child, 'Expected owned stub to still be running'
            try:
                child_alive_after_launcher_exit = kernel.WaitForSingleObject(child, 0) == 0x102
                assert child_alive_after_launcher_exit, 'Launcher must not wait for its child'
                assert kernel.WaitForSingleObject(child, 5000) == 0
            finally:
                kernel.CloseHandle(child)
        results.append({'name': name, 'passed': True, 'argumentCount': len(arguments),
                        'launcherExitSeconds': round(launch_seconds, 3),
                        'childAliveAfterLauncherExit': child_alive_after_launcher_exit,
                        'exactRawTail': True, 'correctTargetAndWorkingDirectory': True})

    # Some binutils builds use an ANSI argv entry point. Keep the command's file
    # argument ASCII while Windows selects the Unicode working directory.
    metadata = subprocess.check_output([str(options.objdump), '-p', launcher.name], cwd=launcher.parent,
                                       text=True, encoding='utf-8', errors='replace')
    imports = re.findall(r'DLL Name:\s*(\S+)', metadata)
    allowed_system = {'kernel32.dll', 'user32.dll', 'msvcrt.dll', 'ucrtbase.dll'}
    assert imports and all(value.lower() in allowed_system or value.lower().startswith('api-ms-win-crt-') for value in imports), imports
    assert re.search(r'Subsystem\s+00000002\s+\(Windows GUI\)', metadata), 'Expected native Windows GUI subsystem'
    assert 'pei-x86-64' in metadata, 'Expected x64 executable'
    binary = launcher.read_bytes()
    assert b'requestedExecutionLevel level="asInvoker" uiAccess="false"' in binary
    assert b'PerMonitorV2' in binary and b'longPathAware' in binary
    result = {'schemaVersion': 1, 'passed': True, 'cases': results, 'caseCount': len(results),
              'launcherSha256': hashlib.sha256(launcher.read_bytes()).hexdigest(),
              'launcherBytes': launcher.stat().st_size, 'imports': imports, 'nativeGuiX64': True,
              'asInvokerManifest': True, 'perMonitorV2Manifest': True, 'longPathAwareManifest': True,
              'requiresExternalDotnetOrGccRuntime': False, 'isolatedPackage': str(root),
              'realApplicationOrGameLaunched': False}
    result_path = options.output / 'launcher-verification.json'
    result_path.write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
