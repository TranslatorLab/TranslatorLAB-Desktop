[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [Parameter(Mandatory=$true)][string]$BuildDirectory,
    [Parameter(Mandatory=$true)][string]$OfflineTranslationRuntimePath,
    [switch]$DownloadModelOnDemand,
    [string]$DotNetPath = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path -Parent $PSScriptRoot
$projectRoot = Split-Path -Parent $sourceRoot
$work = Join-Path $projectRoot 'work'
$fixedOutput = Join-Path $work 'current-release-stage\tools\edge-local-translator'
$fixedBuild = Join-Path $work 'current-release-build\browser'
$fixedRuntime = Join-Path $work 'current-release-stage\resources\offline\runtime'
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([char[]]'\/')
$BuildDirectory = [IO.Path]::GetFullPath($BuildDirectory).TrimEnd([char[]]'\/')
$OfflineTranslationRuntimePath = [IO.Path]::GetFullPath($OfflineTranslationRuntimePath).TrimEnd([char[]]'\/')
if (-not $OutputDirectory.Equals($fixedOutput,[StringComparison]::OrdinalIgnoreCase) -or
    -not $BuildDirectory.Equals($fixedBuild,[StringComparison]::OrdinalIgnoreCase) -or
    -not $OfflineTranslationRuntimePath.Equals($fixedRuntime,[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Edge publication is restricted to the fixed Current work stage/build/runtime. Use Publish-Current.ps1 to update the owned Current package.'
}
function Assert-OrdinaryAncestors([string]$Path) {
    $cursor=[IO.Path]::GetFullPath($Path);$leaf=$true
    while($cursor) {
        $item=Get-Item -LiteralPath $cursor -Force -ErrorAction SilentlyContinue
        if($null -ne $item) {
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Edge payload cannot follow reparse points: $cursor"}
            if(-not $leaf -and -not $item.PSIsContainer){throw "Edge parent is not a directory: $cursor"}
        }
        $parent=Split-Path -Parent $cursor;if(-not $parent -or $parent -eq $cursor){break};$cursor=$parent;$leaf=$false
    }
}
function Assert-OrdinaryTree([string]$Path) {
    Assert-OrdinaryAncestors $Path
    if(-not(Test-Path -LiteralPath $Path -PathType Container)){throw "Expected Edge payload directory: $Path"}
    foreach($item in Get-ChildItem -LiteralPath $Path -Force) {
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Edge payload cannot follow reparse points: $($item.FullName)"}
        if($item.PSIsContainer){Assert-OrdinaryTree $item.FullName}
    }
}
foreach($path in @($OutputDirectory,$BuildDirectory,$OfflineTranslationRuntimePath)){Assert-OrdinaryAncestors $path}
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Output directory must be new.' }
if (Test-Path -LiteralPath $BuildDirectory) { throw 'Build directory must be new.' }
$runtime = (Resolve-Path -LiteralPath $OfflineTranslationRuntimePath).ProviderPath
Assert-OrdinaryTree $runtime
foreach ($relative in @('python\python.exe', 'llama\llama-server.exe', 'models\hy-mt2\Hy-MT2-1.8B-Q4_K_M.gguf')) {
    if ($DownloadModelOnDemand -and $relative.EndsWith('.gguf')) { continue }
    if (!(Test-Path -LiteralPath (Join-Path $runtime $relative) -PathType Leaf)) { throw "Offline model component missing: $relative" }
}
New-Item -ItemType Directory -Path $BuildDirectory | Out-Null
$publish = Join-Path $BuildDirectory 'publish'
& $DotNetPath publish (Join-Path $sourceRoot 'src\EnCn.LiveTranslator.BrowserHost\EnCn.LiveTranslator.BrowserHost.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --artifacts-path (Join-Path $BuildDirectory 'artifacts') -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw 'Browser host build failed.' }
New-Item -ItemType Directory -Path $OutputDirectory,(Join-Path $OutputDirectory 'host'),(Join-Path $OutputDirectory 'extension') | Out-Null
# Explicit file whitelist: no settings, credentials, caches, user text, or duplicate model weights.
$extensionFiles = @('manifest.json','background.js','policy.js','content.js','popup.html','popup.js','popup.css')
foreach ($name in $extensionFiles) { $inputFile=Join-Path $sourceRoot "browser\edge\$name";Assert-OrdinaryAncestors $inputFile;Copy-Item -LiteralPath $inputFile -Destination (Join-Path $OutputDirectory "extension\$name") }
foreach ($name in @('Install.cmd','Uninstall.cmd','Install-EdgeExtension.ps1','Uninstall-EdgeExtension.ps1','README.md')) {
    Copy-Item -LiteralPath (Join-Path $sourceRoot "browser\$name") -Destination (Join-Path $OutputDirectory $name)
}
Copy-Item -LiteralPath (Join-Path $publish 'EnCn.LiveTranslator.BrowserHost.exe') -Destination (Join-Path $OutputDirectory 'host')
Copy-Item -LiteralPath (Join-Path $sourceRoot 'tools\offline\worker.py') -Destination (Join-Path $OutputDirectory 'host\worker.py')
Assert-OrdinaryTree $OutputDirectory
$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'model-location.json'), (@{ runtimeRoot = $runtime } | ConvertTo-Json), $utf8)
$files = @(Get-ChildItem -LiteralPath $OutputDirectory -File -Recurse | Sort-Object FullName | ForEach-Object {
    @{ path = $_.FullName.Substring($OutputDirectory.TrimEnd('\').Length + 1).Replace('\','/'); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(); bytes = $_.Length }
})
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'checksums.json'), (ConvertTo-Json -InputObject $files -Depth 5), $utf8)
Write-Output "Edge extension package: $OutputDirectory"
