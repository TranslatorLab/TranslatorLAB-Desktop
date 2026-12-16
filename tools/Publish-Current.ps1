[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'outputs\EN-CN-Live-Translator-Current'),
    [string]$DotNetPath = 'dotnet', [string]$UnityManagedPath, [string]$CompilerPath,
    [string]$BuildDirectory, [string]$PrivateDlss5RuntimePath, [string]$OfflineTranslationRuntimePath,
    [switch]$CreateArchive,
    # Build and hash the canonical staging tree without touching Current.
    [switch]$DownloadModelOnDemand,
    [string]$GitHubRepository,
    [switch]$StageOnly
)
$ErrorActionPreference = 'Stop'
if ($PrivateDlss5RuntimePath -and $CreateArchive) { throw "Private runtime cannot be archived." }
if ($StageOnly -and $CreateArchive) { throw 'A staging-only build cannot archive the installed Current package.' }
$projectRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$current = [IO.Path]::GetFullPath((Join-Path $projectRoot 'outputs\EN-CN-Live-Translator-Current')).TrimEnd('\')
if (-not $current.Equals([IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase)) {
    throw "This project has one release home: $current. Record updates in STATUS.md and CHANGELOG.md."
}
$work = [IO.Path]::GetFullPath((Join-Path $projectRoot 'work')).TrimEnd('\')
$build = Join-Path $work 'current-release-build'
if ($BuildDirectory -and -not $build.Equals([IO.Path]::GetFullPath($BuildDirectory).TrimEnd([char[]]'\/'),[StringComparison]::OrdinalIgnoreCase)) {
    throw "The Current publisher uses one disposable build directory: $build"
}
$stage = Join-Path $work 'current-release-stage'
$backup = Join-Path $work 'current-release-backup'
function Assert-OrdinaryAncestors([string]$Path) {
    $cursor = [IO.Path]::GetFullPath($Path)
    $leaf = $true
    while ($cursor) {
        $item = Get-Item -LiteralPath $cursor -Force -ErrorAction SilentlyContinue
        if ($null -ne $item) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Release paths cannot follow reparse points: $cursor" }
            if (-not $leaf -and -not $item.PSIsContainer) { throw "Release parent is not a directory: $cursor" }
        }
        $parent = Split-Path -Parent $cursor
        if (-not $parent -or $parent -eq $cursor) { break }
        $cursor = $parent; $leaf = $false
    }
}
function Assert-OrdinaryTree([string]$Path) {
    Assert-OrdinaryAncestors $Path
    if (-not (Test-Path -LiteralPath $Path)) { return }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "Expected directory: $Path" }
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Release paths cannot follow reparse points: $($item.FullName)" }
        if ($item.PSIsContainer) { Assert-OrdinaryTree $item.FullName }
    }
}
function Reset-Workspace([string]$Path) {
    $resolved = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if (-not $resolved.StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase) -or $resolved.Equals($work,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Disposable build paths must remain inside the project work directory.'
    }
    if (Test-Path -LiteralPath $resolved) {
        Assert-OrdinaryTree $resolved
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
# Resolve and validate every recursive target before removal; no shell handoffs.
foreach ($path in @($build,$stage,$backup)) {
    if (-not [IO.Path]::GetFullPath($path).StartsWith($work+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Workspace escapes project work.' }
    Assert-OrdinaryAncestors $path
}
Assert-OrdinaryAncestors $current
Assert-OrdinaryTree $build
Assert-OrdinaryTree $stage
if ($CreateArchive) {
    Assert-OrdinaryAncestors ($current+'.zip')
    if (Test-Path -LiteralPath ($current+'.zip')) { throw 'Remove or preserve the existing archive explicitly before creating another one.' }
}
Reset-Workspace $build
Reset-Workspace $stage
$payload = @{OutputDirectory=$stage; BuildDirectory=$build; DotNetPath=$DotNetPath; PayloadOnly=$true}
foreach ($name in @('UnityManagedPath','CompilerPath','PrivateDlss5RuntimePath','OfflineTranslationRuntimePath')) {
    if ($PSBoundParameters[$name]) { $payload[$name] = $PSBoundParameters[$name] }
}
if ($DownloadModelOnDemand) { $payload.DownloadModelOnDemand = $true }
$result = & (Join-Path $PSScriptRoot 'Publish-Release.ps1') @payload
if (-not (Test-Path -LiteralPath (Join-Path $stage 'EnCn.LiveTranslator.exe'))) { throw 'No valid staged launcher.' }
$sourceLog = Join-Path (Split-Path -Parent $PSScriptRoot) 'CHANGELOG.md'
if (Test-Path -LiteralPath $sourceLog) { Copy-Item -LiteralPath $sourceLog -Destination (Join-Path $stage 'CHANGELOG.md') }
$edgeOutput = Join-Path $stage 'tools\edge-local-translator'
$edgeRuntime = Join-Path $stage 'resources\offline\runtime'
if (-not (Test-Path -LiteralPath $edgeRuntime -PathType Container)) { throw 'The Current package requires the HY runtime before assembling its Edge extension.' }
$null = & (Join-Path $PSScriptRoot 'Publish-EdgeExtension.ps1') -OutputDirectory $edgeOutput -BuildDirectory (Join-Path $build 'browser') -OfflineTranslationRuntimePath $edgeRuntime -DownloadModelOnDemand:$DownloadModelOnDemand -DotNetPath $DotNetPath
Assert-OrdinaryTree $edgeOutput
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText((Join-Path $edgeOutput 'model-location.json'),(@{runtimeRoot='../../resources/offline/runtime'} | ConvertTo-Json),$utf8)
foreach ($doc in @('CHANGELOG.md','docs\DIRECTORY_LAYOUT.md','resources\dlss5\native\PROVENANCE.md','tools\edge-local-translator\README.md')) {
    $path = Join-Path $stage $doc
    if (Test-Path -LiteralPath $path) {
        $clean = [IO.File]::ReadAllText($path).Replace((Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'outputs\EN-CN-Live-Translator-Current'),'<install>').Replace($projectRoot,'<project>')
        [IO.File]::WriteAllText($path,$clean,$utf8)
    }
}
$edgeChecksum = Join-Path $edgeOutput 'checksums.json'
$edgeFiles = @(Get-ChildItem -LiteralPath $edgeOutput -Recurse -File -Force | Where-Object { $_.FullName -ne $edgeChecksum } | Sort-Object FullName | ForEach-Object {
    @{path=$_.FullName.Substring($edgeOutput.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant();bytes=$_.Length}
})
[IO.File]::WriteAllText($edgeChecksum,(ConvertTo-Json -InputObject $edgeFiles -Depth 5),$utf8)
# The final whitelist includes CHANGELOG and Edge; the checksum list excludes itself.
Assert-OrdinaryTree $stage
# The update host reuses the app's existing self-contained runtime. Ship only four extra files.
$helperBuild = Join-Path $build 'update-host'
& $DotNetPath publish (Join-Path $PSScriptRoot '..\src\TranslatorLab.Updater\TranslatorLab.Updater.csproj') -c Release -o $helperBuild | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Update host build failed.' }
$helperList = foreach ($entry in Get-ChildItem $helperBuild -File | Sort-Object Name) {
    $dest = Join-Path $stage ('app\'+$entry.Name)
    if ($entry.Name.StartsWith('TranslatorLab.Updater.')) { Copy-Item -LiteralPath $entry.FullName -Destination $dest }
    $digest = (Get-FileHash -LiteralPath $entry.FullName).Hash.ToLowerInvariant()
    if ((Get-FileHash -LiteralPath $dest).Hash -ne $digest) { throw "Update runtime mismatch $dest" }
    $digest+'  '+$entry.Name
}
[IO.File]::WriteAllLines((Join-Path $stage 'app\Updater.files'),[string[]]$helperList,$utf8)
Copy-Item "$PSScriptRoot\..\NOTICE.txt" $stage
Copy-Item "$PSScriptRoot\..\LICENSE" $stage
Copy-Item "$PSScriptRoot\Verify-Release.py" "$stage\tools"
# Only explicit public stages carry a repository. Never inherit a workstation endpoint.
if ($GitHubRepository) {
    if (!$StageOnly -or $PrivateDlss5RuntimePath -or $GitHubRepository -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z') { throw 'Expected a standard stage and OWNER/REPO.' }
    [IO.File]::WriteAllText((Join-Path $stage 'update-url.txt'), ('https://github.com/'+$GitHubRepository+'/'), $utf8)
}
if ($GitHubRepository) {
    # Keep local development history and workstation references out of public builds.
    Copy-Item -LiteralPath (Join-Path $stage 'docs\README.md') -Destination (Join-Path $stage 'CHANGELOG.md') -Force
}
$stageChecksums = Join-Path $stage 'diagnostics\SHA256SUMS.txt'
$null = New-Item -ItemType Directory -Path (Split-Path -Parent $stageChecksums) -Force
$stageHashes = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force | Where-Object { $_.FullName -ne $stageChecksums } | Sort-Object FullName | ForEach-Object {
    (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()+'  '+$_.FullName.Substring($stage.Length+1).Replace('\','/')
})
[IO.File]::WriteAllText($stageChecksums,(($stageHashes -join "`n")+"`n"),$utf8)
# User reports are retained in the same home and never removed during package updates.
if (-not $StageOnly) {
    & (Join-Path $PSScriptRoot 'Update-CurrentPackage.ps1') -StageDirectory $stage -CurrentDirectory $current -BackupDirectory $backup
}
if ($CreateArchive) {
    $archive = $current + '.zip'
    # A developer's Current may contain installed games, translations and saves.
    # Only the newly generated whitelist stage is eligible for archiving.
    Compress-Archive -LiteralPath $stage -DestinationPath $archive -CompressionLevel Optimal -Force
}
[pscustomobject]@{version=$result.version; outputDirectory=$current; buildDirectory=$build;
    launcher=(Join-Path $current 'EnCn.LiveTranslator.exe');
    fileCount=@(Get-ChildItem -LiteralPath $(if($StageOnly){$stage}else{$current}) -Recurse -File).Count;
    archive=$(if($CreateArchive){$current+'.zip'}else{$null}); updatedInPlace=(-not $StageOnly); stageDirectory=$stage}
