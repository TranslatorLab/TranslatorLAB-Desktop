# TranslatorLAB 1.4.170 离线升级工具

适用于 Windows 10 / 11 x64 的官方标准版 1.4.131、1.4.132 和 1.4.134 至 1.4.169。工具只识别已登记的发行清单。1.4.170 开始使用新的发行签名和 Desktop 更新通道。完成这一次升级后，可在软件内通过「帮助 → 检查更新」获取后续版本。

保存进度，退出 TranslatorLAB、字幕查看器和相关辅助程序。运行升级工具，选择原安装目录并核对版本。升级完成后从原目录启动 `TranslatorLAB.exe`。1.4.131 的旧快捷方式如果指向 `EnCn.LiveTranslator.exe`，请改指向新文件。若中途断电，请保留原路径和 `.update-*` 文件夹，用同一 Windows 用户重新打开本工具，先恢复再升级。

## Rebuild on Windows x64

Run the PowerShell commands below from the repository root. The reference build uses .NET SDK 8.0.421, the .NET 8.0.27 Windows x64 runtime packs and CPython 3.12.10 with zlib 1.3.1. The Python script uses the standard library. Its raw DEFLATE settings require Python 3.11 or later. Other zlib builds may produce different compressed bytes.

Place these two unmodified assets from the [1.4.170 release](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/tag/v1.4.170) together in a folder outside the checkout.

| Input | SHA-256 |
| --- | --- |
| [TranslatorLAB-Windows-x64.zip](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/download/v1.4.170/TranslatorLAB-Windows-x64.zip) | `fb5101c1a5de7f5650ad864e6dd12cc105092bfeddd275df16bf8cca8b9c12ab` |
| [repair.bin](https://github.com/TranslatorLab/TranslatorLAB-Desktop/releases/download/v1.4.170/repair.bin) | `1446afd2c82234ec7329ba6bcaa984d1f3ba8d7dc19bc37f65f75944febae0a7` |

```powershell
$inputs = Read-Host 'Folder containing the two 1.4.170 assets'
$project = 'tools/Upgrade170/Upgrade170.csproj'
$work = Join-Path ([IO.Path]::GetTempPath()) ('upgrade170-' + [Guid]::NewGuid().ToString('N'))
python -I -B tools/Upgrade170/prepare.py "$inputs/TranslatorLAB-Windows-x64.zip" "$inputs/repair.bin"
if ($LASTEXITCODE) { throw 'Payload preparation failed' }
dotnet publish $project -c Release -r win-x64 --self-contained true --artifacts-path "$work/build" -o "$work/publish"
if ($LASTEXITCODE) { throw 'Build failed' }
$exe = "$work/publish/TranslatorLAB-Upgrade-1.4.170.exe"
$probe = Start-Process -FilePath $exe -ArgumentList '--verify-payload' -WindowStyle Hidden -Wait -PassThru
if ($probe.ExitCode) { throw 'Embedded payload verification failed' }
Get-FileHash -Algorithm SHA256 -LiteralPath $exe
```

`prepare.py` checks both input hashes and the pinned `OfflineMap.json`. It copies the original repair data and appends nine compressed files needed by 1.4.131. Each extra file comes from the official ZIP and must match its signed size, hash and compressed range. The resulting `assets/` folder stays outside version control. The signed offline map is specific to this upgrade. Keep its original bytes intact.

| Embedded file | SHA-256 |
| --- | --- |
| `repair.json` | `c61386672b2b100f40f11a0ae052e7e32e43db5c0e5b19dcac06dedede3b24fd` |
| `repair.bin` | `64d830799f3b5e841cb6e19f7bacf4cb050fcbd03d926697b53fe7beae36654d` |

The reference executable has SHA-256 `21c61e754e49f9fa5257826b2224bd6a3e5f18439075c75487cdf9b3f9168c69`. The `--verify-payload` check verifies the offline map signature, embedded hashes and compressed files without opening the upgrade window or touching an installation.

## Integration tests

Use fresh extractions of two official ZIPs as read-only reference folders. Select the inner folders containing `package-layout.json`. The test creates an isolated working copy and exercises the migration using synthetic data. Use a fresh sandbox for each run.

```powershell
$old = Read-Host 'Extracted standard 1.4.131, 1.4.132 or 1.4.134 through 1.4.169 folder'
$new = Read-Host 'Extracted 1.4.170 folder'
dotnet build $project -c Release -p:Exercise=true --artifacts-path "$work/test-build" -o "$work/tests"
if ($LASTEXITCODE) { throw 'Test build failed' }
$sandbox = Join-Path $work ([Guid]::NewGuid().ToString('N'))
dotnet "$work/tests/Upgrade170.Tests.dll" $old $new $sandbox
if ($LASTEXITCODE) { throw 'Migration exercise failed' }
```

Run against 1.4.131 to exercise the retired names and against 1.4.169 to exercise the optional ownership record. The tests cover damaged indexes, changed files, an exclusive lock, cancellation, rollback, backup contents, repeated runs, interruption recovery and all 686 target files. They check that synthetic project data, translations, models, Edge files and DLSS runtime files survive.
