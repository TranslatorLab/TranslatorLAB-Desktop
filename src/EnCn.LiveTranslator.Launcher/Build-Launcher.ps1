[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'bin\Release'),
    [string] $CompilerPath
)
$ErrorActionPreference = 'Stop'

if (-not $CompilerPath) {
    $compilerCommand = Get-Command x86_64-w64-mingw32-g++.exe,g++.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($compilerCommand) { $CompilerPath = $compilerCommand.Source }
}
if (-not $CompilerPath) {
    $wingetPackages = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages'
    if (Test-Path -LiteralPath $wingetPackages) {
        $CompilerPath = Get-ChildItem -LiteralPath $wingetPackages -Directory -Filter 'BrechtSanders.WinLibs*' |
            ForEach-Object { Join-Path $_.FullName 'mingw64\bin\x86_64-w64-mingw32-g++.exe' } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}

if (-not $CompilerPath -or -not (Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw 'An x64 MinGW-w64 C++ compiler is required. Pass its g++.exe path with -CompilerPath.'
}
$CompilerPath = (Resolve-Path -LiteralPath $CompilerPath).ProviderPath
$toolDirectory = Split-Path -Parent $CompilerPath
$resourceCompiler = Join-Path $toolDirectory 'windres.exe'
if (-not (Test-Path -LiteralPath $resourceCompiler)) { $resourceCompiler = Join-Path $toolDirectory 'x86_64-w64-mingw32-windres.exe' }
if (-not (Test-Path -LiteralPath $resourceCompiler)) { throw 'The selected toolchain does not include windres.exe.' }
$target = & $CompilerPath '-dumpmachine'
if ($LASTEXITCODE -ne 0 -or $target -notmatch '^x86_64-.*mingw32$') { throw "Expected an x64 MinGW-w64 target, received: $target" }

$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$executablePath = Join-Path $OutputDirectory 'EnCn.LiveTranslator.exe'
$sourceHashes = @()
foreach ($sourceName in @('Launcher.cpp', 'Launcher.rc', 'Launcher.manifest', 'Logo.ico')) {
    $sourcePath = Join-Path $PSScriptRoot $sourceName
    Copy-Item -LiteralPath $sourcePath -Destination (Join-Path $OutputDirectory $sourceName) -Force
    $sourceHashes += [ordered]@{ Path = $sourceName; Sha256 = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant() }
}
$specArguments = @()
$specOverridePath = $null
$specOverrideSha256 = $null
$compilerSpecsSha256 = $null
$previousPath = $env:PATH
try {
    $env:PATH = $toolDirectory + [IO.Path]::PathSeparator + $previousPath
    # Binutils can use ANSI argv. Use ASCII relative file arguments even when
    # the source/output directory contains Chinese or another Unicode script.
    Push-Location -LiteralPath $OutputDirectory
    try {
        # Newer MinGW GCC adds a default manifest even though Launcher.rc
        # already embeds ours. Override only that endfile item, retaining
        # every other clause from this compiler's original specification.
        $specOutput = & $CompilerPath '-dumpspecs' 2>$null
        if ($LASTEXITCODE -eq 0) {
            $compilerSpecs = $specOutput -join "`n"
            $defaultManifest = '%{!shared:%:if-exists(default-manifest.o%s)}'
            $endfile = [regex]::Match($compilerSpecs, '(?ms)^\*endfile:[ \t]*\r?\n(?<value>.*?)(?=\r?\n\r?\n|\z)')
            if ($endfile.Success -and $endfile.Groups['value'].Value.Contains($defaultManifest)) {
                $originalEndfile = $endfile.Groups['value'].Value
                $override = "*endfile:`n" + $originalEndfile.Replace($defaultManifest, '') + "`n"
                $specOverridePath = Join-Path $OutputDirectory 'Launcher.manifest.specs'
                [IO.File]::WriteAllText($specOverridePath, $override, [Text.UTF8Encoding]::new($false))
                $specArguments = @('-specs=Launcher.manifest.specs')
                $specOverrideSha256 = (Get-FileHash -LiteralPath $specOverridePath -Algorithm SHA256).Hash.ToLowerInvariant()
                $algorithm = [Security.Cryptography.SHA256]::Create()
                try {
                    $compilerSpecsSha256 = [BitConverter]::ToString($algorithm.ComputeHash([Text.Encoding]::UTF8.GetBytes($compilerSpecs))).Replace('-', '').ToLowerInvariant()
                } finally { $algorithm.Dispose() }
            }
        }
        & $resourceCompiler '-i' 'Launcher.rc' '-o' 'Launcher.res.o' '-O' 'coff' '--codepage=65001'
        if ($LASTEXITCODE -ne 0) { throw "Resource compilation failed: $LASTEXITCODE" }
        & $CompilerPath @specArguments '-std=c++17' '-Os' '-Wall' '-Wextra' '-Werror' '-municode' '-mwindows' '-static' '-static-libgcc' '-static-libstdc++' '-fno-exceptions' '-fno-rtti' '-DUNICODE' '-D_UNICODE' '-Wl,--dynamicbase,--nxcompat,--high-entropy-va,--no-insert-timestamp' '-s' 'Launcher.cpp' 'Launcher.res.o' '-o' 'EnCn.LiveTranslator.exe' '-luser32'
        if ($LASTEXITCODE -ne 0) { throw "Launcher compilation failed: $LASTEXITCODE" }
    } finally { Pop-Location }
} finally { $env:PATH = $previousPath }

[pscustomobject]@{
    ExecutablePath = $executablePath
    CompilerPath = $CompilerPath
    Target = $target
    ManifestSpecOverrideApplied = $specArguments.Count -gt 0
    SpecArguments = $specArguments
    SpecOverridePath = $specOverridePath
    SpecOverrideSha256 = $specOverrideSha256
    CompilerSpecsSha256 = $compilerSpecsSha256
    SourceHashes = $sourceHashes
    Bytes = (Get-Item -LiteralPath $executablePath).Length
    Sha256 = (Get-FileHash -LiteralPath $executablePath -Algorithm SHA256).Hash.ToLowerInvariant()
}
