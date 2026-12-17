[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$CompilerPath
)
$ErrorActionPreference = 'Stop'
if (-not $CompilerPath) {
    $command = Get-Command x86_64-w64-mingw32-g++.exe,g++.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $CompilerPath = $command.Source }
}
if (-not $CompilerPath -or -not (Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw 'Pass the x64 MinGW-w64 C++ compiler with -CompilerPath.'
}
$CompilerPath = (Resolve-Path -LiteralPath $CompilerPath).ProviderPath
$target = & $CompilerPath '-dumpmachine'
if ($LASTEXITCODE -ne 0 -or $target -notmatch '^x86_64-.*mingw32$') { throw "Expected x64 MinGW-w64, received: $target" }
$outputPath = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
$sourcePath = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
if ($outputPath.Equals($sourcePath, [StringComparison]::OrdinalIgnoreCase) -or
    $outputPath.StartsWith($sourcePath+'\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Build the GPU transport outside the source directory.'
}
$null = New-Item -ItemType Directory -Path $outputPath -Force
$sourceNames = @('gpu_transport.cpp','gpu_transport.h','gpu_shader.h','feed_gl.h','feed_ipc_v1.h','LICENSE.feeder.txt','PROVENANCE.md')
$sourceNames += 'gpu.rc'
$sourceHashes = @()
foreach ($name in $sourceNames) {
    $sourceFile = Join-Path $PSScriptRoot $name
    if (-not (Test-Path -LiteralPath $sourceFile -PathType Leaf)) { throw "GPU transport build input missing: $name" }
    Copy-Item -LiteralPath $sourceFile -Destination (Join-Path $outputPath $name) -Force
    $sourceHashes += [ordered]@{path=$name; sha256=(Get-FileHash -LiteralPath $sourceFile -Algorithm SHA256).Hash.ToLowerInvariant()}
}
$dllPath = Join-Path $outputPath 'TranslatorLab.Dlss5.Gpu.dll'
$compileArguments = @('-std=c++20','-O2','-shared','-static','-static-libgcc','-static-libstdc++',
    '-Wl,--dynamicbase,--nxcompat,--high-entropy-va,--no-insert-timestamp',
    'gpu_transport.cpp','gpu.res.o','-o','TranslatorLab.Dlss5.Gpu.dll','-ld3d12','-ldxgi','-lopengl32','-lgdi32','-luser32','-ldxguid')
$previousPath = $env:PATH
try {
    $env:PATH = (Split-Path -Parent $CompilerPath) + [IO.Path]::PathSeparator + $previousPath
    Push-Location -LiteralPath $outputPath
    try {
        & windres.exe -i gpu.rc -o gpu.res.o -O coff
        if ($LASTEXITCODE -ne 0) { throw 'GPU metadata compilation failed.' }
        & $CompilerPath @compileArguments *> 'compile.log'
        if ($LASTEXITCODE -ne 0) {
            Get-Content -LiteralPath 'compile.log' -Tail 30 | Write-Host
            throw "GPU transport compilation failed: $LASTEXITCODE"
        }
    } finally { Pop-Location }
} finally { $env:PATH = $previousPath }
$record = [ordered]@{libraryPath=$dllPath; compiler=$CompilerPath; target=$target; arguments=$compileArguments;
    sha256=(Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash.ToLowerInvariant();
    bytes=(Get-Item -LiteralPath $dllPath).Length; sourceHashes=$sourceHashes}
[IO.File]::WriteAllText((Join-Path $outputPath 'build.json'), ($record | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
[pscustomobject]$record
