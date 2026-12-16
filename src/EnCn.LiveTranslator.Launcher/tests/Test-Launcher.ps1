[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\bin\Verification'),
    [string] $CompilerPath,
    [string] $PythonPath = 'python.exe'
)
$ErrorActionPreference = 'Stop'
$launcherBuild = & (Join-Path $PSScriptRoot '..\Build-Launcher.ps1') -OutputDirectory (Join-Path $OutputDirectory 'build') -CompilerPath $CompilerPath
$CompilerPath = $launcherBuild.CompilerPath
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$stub = Join-Path $OutputDirectory 'LauncherStub.exe'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LauncherStub.cpp') -Destination (Join-Path $OutputDirectory 'LauncherStub.cpp') -Force
$toolDirectory = Split-Path -Parent $CompilerPath
$previousPath = $env:PATH
try {
    $env:PATH = $toolDirectory + [IO.Path]::PathSeparator + $previousPath
    Push-Location -LiteralPath $OutputDirectory
    try {
        & $CompilerPath '-std=c++17' '-Os' '-Wall' '-Wextra' '-Werror' '-municode' '-mwindows' '-static' '-static-libgcc' '-static-libstdc++' '-DUNICODE' '-D_UNICODE' '-s' 'LauncherStub.cpp' '-o' 'LauncherStub.exe' '-lshell32'
        if ($LASTEXITCODE -ne 0) { throw "Stub compilation failed: $LASTEXITCODE" }
    } finally { Pop-Location }
} finally { $env:PATH = $previousPath }
& $PythonPath (Join-Path $PSScriptRoot 'verify_launcher.py') '--launcher' $launcherBuild.ExecutablePath '--stub' $stub '--output' $OutputDirectory '--objdump' (Join-Path $toolDirectory 'objdump.exe')
if ($LASTEXITCODE -ne 0) { throw "Launcher verification failed: $LASTEXITCODE" }
