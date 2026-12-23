[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'outputs\TranslatorLAB-Current'),
    [switch]$DownloadModelOnDemand,
    [string]$DotNetPath = 'dotnet',
    [string]$UnityManagedPath,
    [string]$CompilerPath,
    [string]$BuildDirectory,
    # Explicit opt-in: a caller-provided Merserk v7.0 directory, only for this
    # user's private local experiment. No runtime is discovered automatically.
    [string]$PrivateDlss5RuntimePath,
    # Local MT runtime + model files, copied only from a hash-bound allowlist.
    [string]$OfflineTranslationRuntimePath,
    [switch]$CreateArchive,
    # Internal, disposable staging only. User-facing releases use the stable home.
    [switch]$PayloadOnly
)
$ErrorActionPreference = 'Stop'
if ($PrivateDlss5RuntimePath -and $CreateArchive) { throw 'Private runtime cannot be archived.' }
$sourceRoot = Split-Path -Parent $PSScriptRoot
if (-not $PayloadOnly) {
    $forward = @{} + $PSBoundParameters
    $forward.Remove('PayloadOnly')
    if (-not $forward.ContainsKey('OutputDirectory')) { $forward.OutputDirectory = $OutputDirectory }
    & (Join-Path $PSScriptRoot 'Publish-Current.ps1') @forward
    return
}
$workHome = [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $sourceRoot) 'work')).TrimEnd('\') + '\'
$fixedStage = Join-Path $workHome 'current-release-stage'
$fixedBuild = Join-Path $workHome 'current-release-build'
if (-not [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([char[]]'\/').Equals($fixedStage,[StringComparison]::OrdinalIgnoreCase)) {
    throw 'PayloadOnly is restricted to the fixed current-release-stage directory under project work.'
}
if (-not $BuildDirectory) { $BuildDirectory = $fixedBuild }
if (-not [IO.Path]::GetFullPath($BuildDirectory).TrimEnd([char[]]'\/').Equals($fixedBuild,[StringComparison]::OrdinalIgnoreCase)) { throw 'PayloadOnly uses the fixed current-release-build directory under project work.' }
if ($CreateArchive) { throw 'PayloadOnly cannot create an archive.' }
function Assert-OrdinaryAncestors([string]$Path) {
    $cursor = [IO.Path]::GetFullPath($Path)
    $leaf = $true
    while ($cursor) {
        $item = Get-Item -LiteralPath $cursor -Force -ErrorAction SilentlyContinue
        if ($null -ne $item) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Payload paths cannot follow reparse points: $cursor" }
            if (-not $leaf -and -not $item.PSIsContainer) { throw "Payload parent is not a directory: $cursor" }
        }
        $parent = Split-Path -Parent $cursor
        if (-not $parent -or $parent -eq $cursor) { break }
        $cursor = $parent; $leaf = $false
    }
}
function Assert-OrdinaryTree([string]$Path) {
    Assert-OrdinaryAncestors $Path
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "Expected payload directory: $Path" }
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Payload paths cannot follow reparse points: $($item.FullName)" }
        if ($item.PSIsContainer) { Assert-OrdinaryTree $item.FullName }
    }
}
Assert-OrdinaryAncestors $OutputDirectory
Assert-OrdinaryAncestors $BuildDirectory
function Get-NormalizedDirectory([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $volumeRoot = [IO.Path]::GetPathRoot($full)
    if ($full.Length -gt $volumeRoot.Length) { return $full.TrimEnd([char[]]'\/') }
    return $full
}
function Test-SameOrNestedDirectory([string]$Candidate, [string]$Parent) {
    return $Candidate.Equals($Parent, [StringComparison]::OrdinalIgnoreCase) -or
        $Candidate.StartsWith($Parent.TrimEnd([char[]]'\/') + '\', [StringComparison]::OrdinalIgnoreCase)
}
function Assert-NoRetiredTranslationPayload([string]$PublishedDirectory) {
    foreach ($file in Get-ChildItem -LiteralPath $PublishedDirectory -Recurse -File) {
        $relative = $file.FullName.Substring($PublishedDirectory.Length + 1).Replace('\', '/')
        if ($file.Name -match '^(azure-cli|codex)[^/]*\.(zip|msi|exe)$' -or $relative -match '^resources/setup/' -or $relative -match '(^|/)opus-en-zh/') {
            throw "Retired translation/login component cannot ship in the HY-only package: $relative"
        }
    }
}
function Get-PrivateDlss5RuntimeFiles([string]$RuntimeRoot) {
    Assert-OrdinaryAncestors $RuntimeRoot
    $runtimeItem = Get-Item -LiteralPath $RuntimeRoot -Force
    if (-not $runtimeItem.PSIsContainer -or ($runtimeItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'PrivateDlss5RuntimePath must be an ordinary directory, not a file or reparse point.'
    }
    # Only the frame-stream modules used by our adapter. Do not collect the
    # upstream UI, downloaders, saved config, jobs, images or live player.
    $requiredFiles = @(
        'LICENSE', 'src\__init__.py', 'src\core\__init__.py',
        'src\core\paths.py', 'src\core\runtime.py', 'src\core\jobs.py',
        'src\core\gpu_detection.py', 'src\core\gpu_selection.py',
        'bin\runtime\host\nvngx.dll', 'bin\runtime\host\dxgi.dll',
        'bin\runtime\host\LICENSE-NVIDIA-DLSS.txt', 'bin\runtime\host\LICENSE-ReShade.txt',
        'bin\runtime\dlss\nvngx_dlss.dll', 'bin\runtime\dlss\LICENSE-NVIDIA-DLSS.txt',
        'bin\runtime\dlssnr\renodx-dlss5.addon64', 'bin\runtime\dlssnr\nvngx_dlssnr.dll',
        'bin\runtime\dlssnr\LICENSE-RenoDX.txt',
        'bin\ffmpeg\bin\ffmpeg.exe', 'bin\ffmpeg\bin\ffprobe.exe', 'bin\ffmpeg\LICENSE'
    )
    $pythonRelative = 'bin\python-3.13.15-embed-amd64'
    # Preserve the embedded interpreter layout and its complete standard library.
    # numpy/cv2 are the only third-party imports in this frame-stream path;
    # their native libraries, metadata and licenses travel with the package.
    $pythonCoreFiles = @(
        'python.exe', 'pythonw.exe', 'python3.dll', 'python313.dll', 'python313.zip', 'python313._pth',
        'python.cat', 'LICENSE.txt', 'vcruntime140.dll', 'vcruntime140_1.dll',
        'libcrypto-3.dll', 'libffi-8.dll', 'libssl-3.dll', 'sqlite3.dll',
        '_asyncio.pyd', '_bz2.pyd', '_ctypes.pyd', '_decimal.pyd', '_elementtree.pyd', '_hashlib.pyd',
        '_lzma.pyd', '_multiprocessing.pyd', '_overlapped.pyd', '_queue.pyd', '_socket.pyd',
        '_sqlite3.pyd', '_ssl.pyd', '_uuid.pyd', '_wmi.pyd', '_zoneinfo.pyd',
        'pyexpat.pyd', 'select.pyd', 'unicodedata.pyd', 'winsound.pyd'
    )
    $requiredFiles += @($pythonCoreFiles | ForEach-Object { "$pythonRelative\$_" })
    $siteRelative = "$pythonRelative\Lib\site-packages"
    $requiredDirectories = @("$siteRelative\numpy", "$siteRelative\numpy.libs", "$siteRelative\cv2")
    foreach ($metadataPattern in @('numpy-*.dist-info', 'opencv_python_headless-*.dist-info')) {
        $metadata = @(Get-ChildItem -LiteralPath (Join-Path $RuntimeRoot $siteRelative) -Directory -Filter $metadataPattern)
        if ($metadata.Count -ne 1) { throw "DLSS5 Python requires exactly one metadata directory for $metadataPattern." }
        $requiredDirectories += "$siteRelative\$($metadata[0].Name)"
    }
    $payload = New-Object 'System.Collections.Generic.List[System.IO.FileInfo]'
    foreach ($relative in $requiredFiles) {
        $path = Join-Path $RuntimeRoot $relative
        Assert-OrdinaryAncestors $path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Private DLSS5 payload is incomplete: $relative" }
        $file = Get-Item -LiteralPath $path -Force
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "DLSS5 payload cannot contain a reparse point: $relative" }
        # Empty __init__.py files are valid Python package markers.
        if ($file.Length -eq 0 -and $file.Name -ne '__init__.py') { throw "Private DLSS5 payload is empty: $relative" }
        $payload.Add($file)
    }
    $excludedDirectory = '(?i)(^|[\\/])(__pycache__|\.pytest_cache|\.mypy_cache|tests|logs?|jobs?|cache|\.cache|outputs?|saves?|persistent)([\\/]|$)'
    $excludedExtension = '(?i)^\.(pyc|pyo|log|tmp|bak|png|jpe?g|webp|gif|bmp|tiff?|avif|svg|ico|mp[34]|wav|avi|mkv|webm|db|sqlite[3]?)$'
    foreach ($relativeDirectory in $requiredDirectories) {
        $directory = Join-Path $RuntimeRoot $relativeDirectory
        Assert-OrdinaryTree $directory
        if (-not (Test-Path -LiteralPath $directory -PathType Container)) { throw "Private DLSS5 dependency is missing: $relativeDirectory" }
        $entries = @((Get-Item -LiteralPath $directory -Force)) + @(Get-ChildItem -LiteralPath $directory -Recurse -Force)
        foreach ($entry in $entries) {
            $relative = $entry.FullName.Substring($RuntimeRoot.Length + 1)
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "DLSS5 dependency cannot contain a reparse point: $relative" }
            if ($entry.PSIsContainer -or $relative -match $excludedDirectory -or $entry.Extension -match $excludedExtension -or
                $entry.Name -eq 'direct_url.json') { continue }
            $payload.Add($entry)
        }
    }
    # An _pth file must retain relative paths inside the bundle. The process is
    # also started with -I by the application; no machine pip/site-packages is used.
    $pythonRoot = Join-Path $RuntimeRoot $pythonRelative
    foreach ($line in Get-Content -LiteralPath (Join-Path $pythonRoot 'python313._pth')) {
        $entry = $line.Trim()
        if (-not $entry -or $entry.StartsWith('#') -or $entry -eq 'import site') { continue }
        if ([IO.Path]::IsPathRooted($entry) -or $entry -match '^import\s') { throw 'DLSS5 Python _pth contains a nonportable entry.' }
        $resolved = [IO.Path]::GetFullPath((Join-Path $pythonRoot $entry))
        if (-not (Test-SameOrNestedDirectory $resolved $RuntimeRoot)) { throw 'DLSS5 Python _pth escapes the bundled runtime.' }
    }
    return @($payload | Sort-Object FullName -Unique)
}
function Assert-NoPrebundledDlss5Runtime([string]$PublishedDirectory) {
    if (Test-Path -LiteralPath (Join-Path $PublishedDirectory 'resources\dlss5\runtime')) {
        throw 'DLSS5 runtime binaries must enter only through the explicit PrivateDlss5RuntimePath parameter.'
    }
}
$outputPath = Get-NormalizedDirectory $OutputDirectory
$archivePath = $outputPath + '.zip'
if (Test-Path -LiteralPath $outputPath) { throw 'OutputDirectory must be new. Existing releases are never overwritten.' }
if ($CreateArchive -and (Test-Path -LiteralPath $archivePath)) { throw 'The requested archive already exists.' }
if (-not $BuildDirectory) { throw 'The internal publisher requires its fixed work build directory.' }
$buildRoot = Get-NormalizedDirectory $BuildDirectory
if ((Test-SameOrNestedDirectory $outputPath $buildRoot) -or (Test-SameOrNestedDirectory $buildRoot $outputPath)) {
    throw 'OutputDirectory and BuildDirectory must not overlap.'
}
if (Test-Path -LiteralPath $buildRoot) { throw 'BuildDirectory must be new to prevent stale publish files.' }
$null = New-Item -ItemType Directory -Path $buildRoot -Force
$published = Join-Path $buildRoot 'publish'
$appProject = Join-Path $sourceRoot 'src\TranslatorLab.App\TranslatorLab.App.csproj'
[xml]$projectXml = Get-Content -LiteralPath $appProject -Raw
$version = [string]$projectXml.Project.PropertyGroup.Version
$releaseNotesPath = Join-Path $sourceRoot ("RELEASE_NOTES_v${version}.md")
if (-not (Test-Path -LiteralPath $releaseNotesPath -PathType Leaf)) { throw "Release notes missing for application version $version." }
$dlss5Bundle = $null
$dlss5Payload = @()
if ($PrivateDlss5RuntimePath) {
    $dlss5RuntimeRoot = Get-NormalizedDirectory $PrivateDlss5RuntimePath
    if ((Test-SameOrNestedDirectory $outputPath $dlss5RuntimeRoot) -or (Test-SameOrNestedDirectory $buildRoot $dlss5RuntimeRoot) -or
        (Test-SameOrNestedDirectory $dlss5RuntimeRoot $outputPath) -or (Test-SameOrNestedDirectory $dlss5RuntimeRoot $buildRoot)) {
        throw 'Private DLSS5 input must not overlap the package or build directory.'
    }
    $dlss5Payload = @(Get-PrivateDlss5RuntimeFiles $dlss5RuntimeRoot)
    $dlss5Bundle = [ordered]@{schemaVersion=1; product='Merserk DLSS 5 Visual Enhancer'; upstreamRelease='v7.0';
        sourceUrl='https://github.com/Merserk/dlss5-visual-enhancer/releases/tag/v7.0';
        architecture='x64'; distribution='private-local-test-only'; publicReleaseAllowed=$false;
        integration='experimental-community-frame-stream-adapter'; officialNvidiaIntegration=$false;
        provenance='Caller-selected runtime directory; individual copied bytes are SHA256-verified. This is not a signature attestation.';
        pythonLayout='bin/python-3.13.15-embed-amd64'; pythonDependencies=@('numpy','numpy.libs','cv2');
        fileCount=$dlss5Payload.Count}
}
$stages = @()
function Invoke-DotnetStage([string]$Name, [string[]]$Arguments) {
    $log = Join-Path $buildRoot ($Name + '.log')
    & $DotNetPath @Arguments *> $log
    $stageExitCode = $LASTEXITCODE
    if ($stageExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 30 | Write-Host
        throw "Build stage '$Name' failed; see $log"
    }
    $script:stages += [ordered]@{name=$Name; exitCode=$stageExitCode}
}
Push-Location -LiteralPath $sourceRoot
try {
    if ($UnityManagedPath) {
        Invoke-DotnetStage 'unity' @('build','src\TranslatorLab.UnityPlugin\TranslatorLab.UnityPlugin.csproj','-c','Release',"-p:UnityManagedPath=$UnityManagedPath",'-v:minimal')
    }
    Invoke-DotnetStage 'publish' @('publish',$appProject,'-c','Release','-r','win-x64','--self-contained','true','-p:Platform=x64','-p:WindowsAppSDKSelfContained=true','-o',$published,'-v:minimal')
    # Resolve the viewer's own SDK without changing the WinUI solution SDK.
    Push-Location -LiteralPath (Join-Path $sourceRoot 'src\TranslatorLab.Captions')
    try {
        Invoke-DotnetStage 'caption-viewer' @('publish','TranslatorLab.Captions.csproj','-c','Release','-r','win-x64','--self-contained','true','-o',(Join-Path $published 'resources\caption-viewer'),'-v:minimal')
    }
    finally { Pop-Location }
    $gameCheckerPublish = Join-Path $buildRoot 'game-checker'
    Invoke-DotnetStage 'game-checker' @('publish','src\TranslatorLab.Diagnostics\TranslatorLab.Diagnostics.csproj','-c','Release','-r','win-x64','--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true','-o',$gameCheckerPublish,'-v:minimal')
    $launcherArguments = @{OutputDirectory=(Join-Path $buildRoot 'launcher')}
    if ($CompilerPath) { $launcherArguments.CompilerPath = $CompilerPath }
    $launcher = & (Join-Path $sourceRoot 'src\TranslatorLab.Launcher\Build-Launcher.ps1') @launcherArguments
    $gpuArguments = @{OutputDirectory=(Join-Path $buildRoot 'dlss5-gpu'); CompilerPath=$launcher.CompilerPath}
    $gpuTransport = & (Join-Path $sourceRoot 'tools\dlss5\native\Build-GpuTransport.ps1') @gpuArguments
    $gpuPublishDirectory = Join-Path $published 'resources\dlss5\native'
    $null = New-Item -ItemType Directory -Path $gpuPublishDirectory -Force
    Copy-Item -LiteralPath $gpuTransport.libraryPath -Destination (Join-Path $gpuPublishDirectory 'TranslatorLab.Dlss5.Gpu.dll')
    foreach ($notice in @('LICENSE.feeder.txt','PROVENANCE.md')) {
        Copy-Item -LiteralPath (Join-Path $sourceRoot ('tools\dlss5\native\'+$notice)) -Destination (Join-Path $gpuPublishDirectory $notice)
    }
    $stages += [ordered]@{name='dlss5-gpu';exitCode=0;sha256=$gpuTransport.sha256;sourceHashes=$gpuTransport.sourceHashes}
} finally { Pop-Location }

$required = @('TranslatorLab.App.exe','TranslatorLab.App.pri','coreclr.dll','Microsoft.UI.Xaml.dll',
    'resources\bridge\bridge.rpy','resources\bridge\rpgmaker\TranslatorLab_RPGMaker.js','resources\offline\worker.py',
    'resources\bridge\dlss5.rpy','resources\bridge\dlss5_compat.rpy','resources\bridge\dlss5_video.rpy','resources\bridge\dlss5_notifications.rpy','resources\dlss5\scripts\host.py','resources\dlss5\scripts\runtime_adapter.py',
    'resources\dlss5\scripts\probe.py','resources\dlss5\scripts\video_buffer.py','resources\dlss5\scripts\gpu_runtime.py','resources\dlss5\scripts\THIRD_PARTY.md',
    'resources\dlss5\native\TranslatorLab.Dlss5.Gpu.dll','resources\dlss5\native\LICENSE.feeder.txt','resources\dlss5\native\PROVENANCE.md',
    'resources\caption-viewer\TranslatorLab.Captions.exe','resources\unity-loader\BepInEx\plugins\TranslatorLab.UnityPlugin.dll','resources\unity-loader\.doorstop_version',
    'resources\unity-il2cpp\winhttp.dll','resources\unity-il2cpp\TranslatorLab.UnityIl2Cpp.dll',
    'resources\unity-il2cpp\LICENSE','resources\unity-il2cpp\PROVENANCE.md')
foreach ($file in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $published $file) -PathType Leaf)) { throw "Published payload missing: $file" }
}
if (-not (Test-Path -LiteralPath $launcher.ExecutablePath -PathType Leaf)) { throw 'Native launcher missing.' }
$expectedAssemblyVersion = [string]$projectXml.Project.PropertyGroup.AssemblyVersion
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($launcher.ExecutablePath).FileVersion -ne $expectedAssemblyVersion) {
    throw 'Native launcher version must match the application; update Launcher.rc before publishing.'
}
Assert-NoRetiredTranslationPayload $published
Assert-NoPrebundledDlss5Runtime $published
Assert-OrdinaryTree $published

$null = New-Item -ItemType Directory -Path $outputPath
foreach ($directory in @('app','resources','docs','tools','diagnostics\symbols','licenses\launcher')) {
    $null = New-Item -ItemType Directory -Path (Join-Path $outputPath $directory) -Force
}
$utf8 = New-Object System.Text.UTF8Encoding($false)
$mapping = @()
foreach ($file in Get-ChildItem -LiteralPath $published -Recurse -File) {
    $relative = $file.FullName.Substring($published.Length + 1)
    if ($relative.StartsWith('resources\', [StringComparison]::OrdinalIgnoreCase)) {
        $destination = $relative
    } elseif ($file.Extension -eq '.pdb') {
        continue
    } elseif ($relative -notmatch '[\\/]' -and $file.Name -match '^(LICENSE|COPYING|NOTICE|ThirdPartyNotices)(\.|$)') {
        $destination = 'licenses\runtime\' + $relative
    } else {
        # WinUI PRI, native DLLs, .NET host/deps and framework locales retain
        # their required relative positions inside the application directory.
        $destination = 'app\' + $relative
    }
    $target = Join-Path $outputPath $destination
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
    Copy-Item -LiteralPath $file.FullName -Destination $target
    $originalHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $originalHash) { throw "Copy verification failed: $relative" }
    $mapping += [ordered]@{publishPath=$relative.Replace('\','/'); packagePath=$destination.Replace('\','/'); sha256=$originalHash.ToLowerInvariant()}
}
Copy-Item -LiteralPath $launcher.ExecutablePath -Destination (Join-Path $outputPath 'TranslatorLAB.exe')
Copy-Item -LiteralPath $releaseNotesPath -Destination (Join-Path $outputPath 'docs\README.md')
Copy-Item -LiteralPath (Join-Path $sourceRoot 'DISTRIBUTION_LAYOUT.md') -Destination (Join-Path $outputPath 'docs\DIRECTORY_LAYOUT.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Analyze-TranslationTimeline.ps1') -Destination (Join-Path $outputPath 'tools\Analyze-TranslationTimeline.ps1')
$gameCheckerTarget = Join-Path $outputPath 'tools\game-checker'
$null = New-Item -ItemType Directory -Path $gameCheckerTarget -Force
foreach ($name in @('TranslatorLab.Diagnostics.exe')) {
    Copy-Item -LiteralPath (Join-Path $gameCheckerPublish $name) -Destination (Join-Path $gameCheckerTarget $name)
}
Copy-Item -LiteralPath (Join-Path $sourceRoot 'tests\bridge\real_game_route_simulation.py') -Destination (Join-Path $gameCheckerTarget 'real_game_route_simulation.py')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'real_game_render_check.py') -Destination (Join-Path $gameCheckerTarget 'real_game_render_check.py')
Copy-Item -LiteralPath (Join-Path $sourceRoot 'tests\bridge\render_fixture.rpy') -Destination (Join-Path $gameCheckerTarget 'render_fixture.rpy')
$languageSource = Get-Content -LiteralPath (Join-Path $sourceRoot 'src\TranslatorLab.Core\RenPyLanguageSupport.cs') -Raw -Encoding UTF8
$languageMatch = [regex]::Match($languageSource, '(?s)private const string MenuTemplate = """\r?\n(.*?)\r?\n        """;')
if (-not $languageMatch.Success) { throw 'Native language fixture template was not found.' }
$languageFixture = [regex]::Replace($languageMatch.Groups[1].Value, '(?m)^        ', '')
[IO.File]::WriteAllText((Join-Path $gameCheckerTarget 'native-language.rpy'), $languageFixture, (New-Object Text.UTF8Encoding($false)))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-GameCompatibility.ps1') -Destination (Join-Path $outputPath 'tools\Test-GameCompatibility.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-AllGames.cmd') -Destination (Join-Path $outputPath '测试全部游戏.cmd')
$licenseSource = Join-Path $sourceRoot 'src\TranslatorLab.Launcher\licenses'
if (Test-Path -LiteralPath $licenseSource) {
    foreach ($file in Get-ChildItem -LiteralPath $licenseSource -Recurse -File) {
        $target = Join-Path $outputPath ('licenses\launcher\' + $file.FullName.Substring($licenseSource.Length + 1))
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}
if ($OfflineTranslationRuntimePath) {
    $offlineRoot = Get-NormalizedDirectory $OfflineTranslationRuntimePath
    Assert-OrdinaryAncestors $offlineRoot
    $offlineManifestPath = Join-Path $offlineRoot 'bundle-manifest.json'
    Assert-OrdinaryAncestors $offlineManifestPath
    $offlineManifest = Get-Content -LiteralPath $offlineManifestPath -Raw | ConvertFrom-Json
    if ($offlineManifest.schemaVersion -ne 1 -or !$offlineManifest.files) { throw 'Invalid offline runtime manifest.' }
    $hyFiles = @($offlineManifest.files | Where-Object {
        $path = ([string]$_.path).Replace('\','/')
        $path -match '^python/[^/]+$' -or $path -match '^llama/[^/]+$'
    })
    foreach ($required in @('python/python.exe','python/python312.zip','llama/llama-server.exe')) {
        if ($required -notin @($hyFiles | ForEach-Object { ([string]$_.path).Replace('\','/') })) { throw "HY runtime component missing: $required" }
    }
    foreach ($entry in $hyFiles) {
        $relative = [string]$entry.path
        if ([IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[\\/])\.\.([\\/]|$)' -or $relative.Contains(':')) { throw 'Invalid offline runtime path.' }
        $inputFile = [IO.Path]::GetFullPath((Join-Path $offlineRoot $relative))
        Assert-OrdinaryAncestors $inputFile
        if (!(Test-SameOrNestedDirectory $inputFile $offlineRoot)) { throw 'Offline file outside runtime.' }
        if ((Get-Item -LiteralPath $inputFile).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Offline file cannot be a link.' }
        if ((Get-FileHash -LiteralPath $inputFile -Algorithm SHA256).Hash.ToLowerInvariant() -ne $entry.sha256) { throw "Offline runtime hash mismatch: $relative" }
        $target = Join-Path $outputPath ('resources\offline\runtime\' + $relative)
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
        Copy-Item -LiteralPath $inputFile -Destination $target
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Offline runtime copy verification failed: $relative" }
    }
    # The engine payload can come from an older bundle. Its weight selection,
    # custom models and runtime state must never become part of a release.
    $hyFiles += @( & (Join-Path $PSScriptRoot 'offline\Stage-HyModel.ps1') -RuntimeRoot $offlineRoot -OutputRuntime (Join-Path $outputPath 'resources\offline\runtime') -DownloadModelOnDemand:$DownloadModelOnDemand )
    $hyManifest = [ordered]@{schemaVersion=1; models=@('hy-mt3'); modelOnDemand=[bool]$DownloadModelOnDemand; python=$offlineManifest.python; llama=$offlineManifest.llama; files=$hyFiles}
    [IO.File]::WriteAllText((Join-Path $outputPath 'resources\offline\runtime\bundle-manifest.json'), ($hyManifest | ConvertTo-Json -Depth 6), $utf8)
    $hyNotice = "Tencent Hy-MT3 1.8B Q4_K_M (Apache-2.0). Model license and provenance: models/hy-mt3/LICENSE.txt and PROVENANCE.json. llama.cpp license: llama/LICENSE and LICENSE-LLVM-OpenMP. Python license: python/LICENSE.txt. NVIDIA CUDA runtime DLLs are used by the llama GPU backend. No OPUS, CTranslate2, online provider, account credential, or login CLI is bundled."
    [IO.File]::WriteAllText((Join-Path $outputPath 'resources\offline\runtime\THIRD_PARTY.md'), $hyNotice, $utf8)
}
if ($dlss5Bundle) {
    $runtimeTargetRoot = Join-Path $outputPath 'resources\dlss5\runtime'
    $dlss5FileManifest = @()
    foreach ($file in $dlss5Payload) {
        $relative = $file.FullName.Substring($dlss5RuntimeRoot.Length + 1)
        $target = Join-Path $runtimeTargetRoot $relative
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
        $originalHash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        Copy-Item -LiteralPath $file.FullName -Destination $target
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -ne $originalHash) {
            throw "Private DLSS5 copy verification failed: $relative"
        }
        $dlss5FileManifest += [ordered]@{path=$relative.Replace('\','/'); bytes=$file.Length; sha256=$originalHash}
    }
    $dlss5Bundle['files'] = $dlss5FileManifest
    [IO.File]::WriteAllText((Join-Path $runtimeTargetRoot 'runtime-manifest.json'), ($dlss5Bundle | ConvertTo-Json -Depth 6), $utf8)
    $dlss5Notice = @'
PRIVATE LOCAL DLSS5 EXPERIMENT / DLSS5 本机私人试验组件

This package contains a caller-provided subset of Merserk DLSS 5 Visual Enhancer v7.0.
It is an experimental community frame-stream adapter, not a signed or officially
integrated NVIDIA product. File hashes record the copied bytes; they do not certify
authenticity or grant redistribution rights. Keep this test package private.

The upstream MIT source license is resources/dlss5/runtime/LICENSE. NVIDIA, ReShade,
RenoDX, Python, NumPy, OpenCV and FFmpeg retain their own license files inside that runtime.
The adapter boundary is described in resources/dlss5/scripts/THIRD_PARTY.md.

本包仅供使用者本机私人测试，不应分享或公开上传。它使用社区帧流接口，
不代表 NVIDIA 官方签名集成。字节校验用于追踪复制结果，不代表签名验证或再分发授权。
组件各自的许可保留在 resources/dlss5/runtime；集成边界见 scripts/THIRD_PARTY.md。
包内仅额外带入受限短片预处理所需的 FFmpeg/FFprobe 与原许可；不含上游界面、已存配置、ReShade.ini/log、任务、媒体或用户状态。
'@
    [IO.File]::WriteAllText((Join-Path $outputPath 'docs\PRIVATE-DLSS5-LOCAL-TEST-ONLY.txt'), $dlss5Notice, $utf8)
}
[IO.File]::WriteAllText((Join-Path $outputPath 'tools\Preview-UI.cmd'), '@echo off' + "`r`n" + 'start "" "%~dp0..\TranslatorLAB.exe" --ui-preview' + "`r`n", [Text.Encoding]::ASCII)
$packageDistribution = if ($dlss5Bundle) {'private-local-test-only'} else {'standard'}
$layout = [ordered]@{schemaVersion=1; product='TranslatorLAB'; layout='app-resources'; version=$version;
    entryPoint='TranslatorLAB.exe'; application='app/TranslatorLab.App.exe'; resources='resources';
    documentation='docs'; tools='tools'; diagnostics='diagnostics'; licenses='licenses';
    distribution=$packageDistribution; containsPrivateAzureCliBundle=$false; containsPrivateDlss5Runtime=[bool]$dlss5Bundle}
if ($dlss5Bundle) { $layout['publicReleaseAllowed'] = $false }
[IO.File]::WriteAllText((Join-Path $outputPath 'package-layout.json'), ($layout | ConvertTo-Json), $utf8)
[IO.File]::WriteAllText((Join-Path $outputPath 'diagnostics\publish-file-map.json'), ($mapping | ConvertTo-Json -Depth 4), $utf8)
[IO.File]::WriteAllText((Join-Path $outputPath 'diagnostics\build.json'), (@{version=$version; distribution=$packageDistribution; stages=$stages; nativeLauncherSha256=$launcher.Sha256; translationBackend='hy-mt3'; requiresLogin=$false; dlss5Bundle=$dlss5Bundle} | ConvertTo-Json -Depth 7), $utf8)
$rootFiles = @(Get-ChildItem -LiteralPath $outputPath -File | ForEach-Object Name | Sort-Object)
$expectedRootFiles = @('TranslatorLAB.exe','package-layout.json','测试全部游戏.cmd')
if (Compare-Object $expectedRootFiles $rootFiles) { throw 'Unexpected loose files at package root.' }
foreach ($folder in @('bridge','unity-loader','dlss5','resources')) {
    if (Test-Path -LiteralPath (Join-Path $outputPath ('app\' + $folder))) { throw 'Duplicate or misplaced game resources.' }
}
$manifest = foreach ($file in Get-ChildItem -LiteralPath $outputPath -Recurse -File | Sort-Object FullName) {
    $relative = $file.FullName.Substring($outputPath.Length + 1).Replace('\','/')
    (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $relative
}
[IO.File]::WriteAllText((Join-Path $outputPath 'diagnostics\SHA256SUMS.txt'), (($manifest -join "`n") + "`n"), $utf8)
if ($CreateArchive) { Compress-Archive -LiteralPath $outputPath -DestinationPath $archivePath -CompressionLevel Optimal }
[pscustomobject]@{version=$version; outputDirectory=$outputPath; buildDirectory=$buildRoot;
    distribution=$packageDistribution; containsPrivateAzureCliBundle=$false; containsPrivateDlss5Runtime=[bool]$dlss5Bundle;
    launcher=(Join-Path $outputPath 'TranslatorLAB.exe'); fileCount=@(Get-ChildItem -LiteralPath $outputPath -Recurse -File).Count;
    rootFileCount=$rootFiles.Count; archive=$(if ($CreateArchive) {$archivePath} else {$null})}
