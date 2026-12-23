param(
    [Parameter(Mandatory=$true)][string]$RuntimeRoot,
    [Parameter(Mandatory=$true)][string]$OutputRuntime,
    [switch]$DownloadModelOnDemand
)
$ErrorActionPreference = 'Stop'
# Staging is additive and confined to the project work directory.
$workHome = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..\work')).TrimEnd('\') + '\'
$OutputRuntime = [IO.Path]::GetFullPath($OutputRuntime)
if (!$OutputRuntime.StartsWith($workHome,[StringComparison]::OrdinalIgnoreCase)) { throw 'Expected an isolated work directory.' }
function Assert-ModelPath([string]$Path) {
    for ($p = [IO.Path]::GetFullPath($Path); $p; $p = Split-Path -Parent $p) {
        $entry = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
        if ($entry -and ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Linked model path: $p" }
    }
}
$metadata = Join-Path $PSScriptRoot 'hy-mt3'
$manifest = Join-Path $metadata 'PROVENANCE.json'
Assert-ModelPath $manifest
$model = Get-Content -LiteralPath $manifest -Encoding UTF8 -Raw | ConvertFrom-Json
$weights = 'Hy-MT3-1.8B-Q4_K_M.gguf'
if ($model.file -cne $weights -or $model.license -cne 'Apache-2.0' -or $model.licenseFile -cne 'LICENSE.txt') { throw 'Unexpected model provenance.' }
$target = Join-Path $OutputRuntime 'models\hy-mt3'
Assert-ModelPath $target
if (Test-Path -LiteralPath $target) { throw 'A new model staging directory is required.' }
$items = [ordered]@{'LICENSE.txt'=(Join-Path $metadata 'LICENSE.txt'); 'PROVENANCE.json'=$manifest}
if (!$DownloadModelOnDemand) {
    foreach ($folder in @('models\hy-mt3','models\custom')) {
        $candidate = Join-Path (Join-Path $RuntimeRoot $folder) $weights
        Assert-ModelPath $candidate
        if ((Test-Path -LiteralPath $candidate -PathType Leaf) -and (Get-Item -LiteralPath $candidate).Length -eq $model.bytes -and
            (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash -eq $model.sha256) {
            $items[$weights] = $candidate
            break
        }
    }
    if (!$items.Contains($weights)) { throw 'The verified Hy-MT3 1.8B Q4_K_M file is missing. Supply it or use -DownloadModelOnDemand.' }
}
$null = New-Item -ItemType Directory -Path $target -Force
foreach ($name in $items.Keys) {
    $inputFile = $items[$name]
    Assert-ModelPath $inputFile
    $expected = if ($name -eq $weights) { $model.sha256 } elseif ($name -eq 'LICENSE.txt') { $model.licenseSha256 } else { (Get-FileHash -LiteralPath $inputFile -Algorithm SHA256).Hash }
    $outputFile = Join-Path $target $name
    [IO.File]::Copy($inputFile, $outputFile, $false)
    if ((Get-FileHash -LiteralPath $outputFile -Algorithm SHA256).Hash -ne $expected) { throw "Model verification failed: $name" }
    [pscustomobject]@{path="models/hy-mt3/$name"; sha256=$expected.ToLowerInvariant(); bytes=(Get-Item -LiteralPath $outputFile).Length}
}
