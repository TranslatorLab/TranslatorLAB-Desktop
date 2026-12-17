[CmdletBinding()]
param([Parameter(Mandatory)][string]$StageDirectory,[Parameter(Mandatory)][string]$CurrentDirectory,
      [Parameter(Mandatory)][string]$BackupDirectory)
$ErrorActionPreference='Stop'
$stage=[IO.Path]::GetFullPath($StageDirectory).TrimEnd([char[]]'\/')
$current=[IO.Path]::GetFullPath($CurrentDirectory).TrimEnd([char[]]'\/')
$backup=[IO.Path]::GetFullPath($BackupDirectory).TrimEnd([char[]]'\/')
$manifestRelative='diagnostics\current-owned-files.json'
foreach($path in @($stage,$current,$backup)) {
    if($path.TrimEnd([char[]]'\/') -eq [IO.Path]::GetPathRoot($path).TrimEnd([char[]]'\/')){throw 'Package paths cannot be volume roots.'}
}

function Assert-OrdinaryPath([string]$Path) {
    $cursor=[IO.Path]::GetFullPath($Path)
    $leaf=$true
    while($cursor) {
        $item=Get-Item -LiteralPath $cursor -Force -ErrorAction SilentlyContinue
        if($null -ne $item) {
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Package update cannot follow reparse points: $cursor"}
            if(-not $leaf -and -not $item.PSIsContainer){throw "Package parent is not a directory: $cursor"}
        }
        $parent=Split-Path -Parent $cursor
        if(-not $parent -or $parent -eq $cursor){break}
        $cursor=$parent;$leaf=$false
    }
}
function Assert-OrdinaryTree([string]$Path) {
    Assert-OrdinaryPath $Path
    if(-not(Test-Path -LiteralPath $Path)){return}
    if(-not(Test-Path -LiteralPath $Path -PathType Container)){throw "Expected an ordinary directory: $Path"}
    # Examine a link before descending; never enumerate through its target.
    foreach($item in Get-ChildItem -LiteralPath $Path -Force) {
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Package update cannot follow reparse points: $($item.FullName)"}
        # Library is user data, never an installation input or rollback tree.
        if($Path -eq $current -and $item.Name -eq 'Library'){continue}
        if($item.PSIsContainer){Assert-OrdinaryTree $item.FullName}
    }
}
function Safe-Path([string]$Root,[string]$Relative) {
    if([string]::IsNullOrWhiteSpace($Relative) -or [IO.Path]::IsPathRooted($Relative) -or $Relative.Contains(':')){throw "Unsafe package path: $Relative"}
    $parts=$Relative.Replace('/','\').Split('\')
    foreach($part in $parts) {
        if(-not $part -or $part -eq '.' -or $part -eq '..' -or $part.TrimEnd([char[]]' .') -ne $part -or
            $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
            $part -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)'){throw "Unsafe package path: $Relative"}
    }
    if($parts[0] -eq 'Library'){throw "Reserved user library path: $Relative"}
    $value=[IO.Path]::GetFullPath((Join-Path $Root ($parts -join '\')))
    if(-not $value.StartsWith($Root+'\',[StringComparison]::OrdinalIgnoreCase)){throw "Unsafe package path: $Relative"}
    Assert-OrdinaryPath $value
    return $value
}
function File-Hash([string]$Path) {
    Assert-OrdinaryPath $Path
    if(-not(Test-Path -LiteralPath $Path)){return $null}
    if(-not(Test-Path -LiteralPath $Path -PathType Leaf)){throw "Package file is a directory: $Path"}
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}
function Assert-Hash([string]$Path,[AllowNull()][string]$Expected) {
    $actual=File-Hash $Path
    if(($actual -or $Expected) -and $actual -ne $Expected){throw "Package bytes changed during update; preserved: $Path"}
}
foreach($a in @($stage,$current,$backup)) {
    foreach($b in @($stage,$current,$backup)) {
        if(-not $a.Equals($b,[StringComparison]::OrdinalIgnoreCase) -and $a.StartsWith($b+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Package, stage and rollback paths must not overlap.'}
    }
    Assert-OrdinaryTree $a
}
if($stage -eq $current -or $backup -eq $current -or $stage -eq $backup){throw 'Distinct paths required.'}
if(-not(Test-Path -LiteralPath $stage -PathType Container)){throw 'Stage directory is missing.'}

$old=@{}
$previousManifest=Safe-Path $current $manifestRelative
$manifestHash=File-Hash $previousManifest
if($manifestHash) {
    if((Get-Item -LiteralPath $previousManifest).Length -gt 64MB){throw 'Current ownership manifest is too large.'}
    $document=Get-Content -LiteralPath $previousManifest -Raw -Encoding UTF8 | ConvertFrom-Json
    if($document.schemaVersion -ne 1 -or -not $document.files -or @($document.files).Count -gt 100000){throw 'Invalid Current ownership manifest.'}
    foreach($row in $document.files) {
        if($row.path -isnot [string] -or $row.sha256 -isnot [string] -or $row.sha256 -notmatch '^[a-fA-F0-9]{64}$'){throw 'Invalid Current ownership entry.'}
        $relative=$row.path.Replace('/','\')
        $null=Safe-Path $current $relative
        if($relative -eq $manifestRelative -or $old.ContainsKey($relative)){throw 'Duplicate or reserved Current ownership entry.'}
        $old[$relative]=$row.sha256
    }
    if((-not $old.ContainsKey('TranslatorLAB.exe') -and -not $old.ContainsKey('EnCn.LiveTranslator.exe')) -or -not $old.ContainsKey('package-layout.json')){throw 'Incomplete Current ownership manifest.'}
}elseif((Test-Path -LiteralPath (Join-Path $current 'TranslatorLAB.exe')) -or (Test-Path -LiteralPath (Join-Path $current 'EnCn.LiveTranslator.exe'))){throw 'Existing release has no ownership record; do not overwrite unknown bytes.'}

$new=@{}
foreach($file in Get-ChildItem -LiteralPath $stage -Recurse -File -Force) {
    $relative=$file.FullName.Substring($stage.Length+1)
    $null=Safe-Path $stage $relative
    if($relative -eq $manifestRelative){throw 'Stage must not supply the Current ownership record.'}
    $new[$relative]=File-Hash $file.FullName
}
if(-not $new.ContainsKey('TranslatorLAB.exe') -or -not $new.ContainsKey('package-layout.json')){throw 'Incomplete stage.'}
$paths=@(@($new.Keys)+@($old.Keys) | Sort-Object -Unique)
$expected=@{}
foreach($relative in $paths) {
    $target=Safe-Path $current $relative
    $hash=File-Hash $target
    if($old.ContainsKey($relative)) {
        if($hash -ne $old[$relative]){throw "Locally modified or missing package file preserved: $relative"}
    }elseif($hash){throw "Unknown conflicting file preserved: $relative"}
    $expected[$relative]=$hash
}
# Byte-identical repeats leave the manifest and rollback history unchanged.
$needsUpdate= -not $manifestHash -or $new.Count -ne $old.Count
foreach($relative in $new.Keys){if(-not $old.ContainsKey($relative) -or $new[$relative] -ne $old[$relative]){$needsUpdate=$true}}
if(-not $needsUpdate){return}

$createdDirectories=[Collections.Generic.List[string]]::new()
$temporaryFiles=[Collections.Generic.List[string]]::new()
$changed=[Collections.Generic.List[object]]::new()
$transaction=Join-Path $backup ([Guid]::NewGuid().ToString('N'))
function Ensure-Directory([string]$Path) {
    Assert-OrdinaryPath $Path
    if(Test-Path -LiteralPath $Path){if(-not(Test-Path -LiteralPath $Path -PathType Container)){throw "Expected directory: $Path"};return}
    $parent=Split-Path -Parent $Path
    if($parent){Ensure-Directory $parent}
    $null=New-Item -ItemType Directory -Path $Path
    $createdDirectories.Add($Path)
    Assert-OrdinaryPath $Path
}
function New-Temporary([string]$Target) {
    Ensure-Directory (Split-Path -Parent $Target)
    $temporary=$Target+'.'+[Guid]::NewGuid().ToString('N')+'.current-update.tmp'
    Assert-OrdinaryPath $temporary
    $stream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    $temporaryFiles.Add($temporary)
    return @{path=$temporary;stream=$stream}
}
function Save-Original([string]$Relative,[string]$Target,[AllowNull()][string]$Hash) {
    if(-not $Hash){return $null}
    $saved=Safe-Path $transaction $Relative
    Ensure-Directory (Split-Path -Parent $saved)
    Assert-Hash $Target $Hash
    $inputStream=[IO.File]::Open($Target,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        $outputStream=[IO.File]::Open($saved,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try{$inputStream.CopyTo($outputStream);$outputStream.Flush($true)}finally{$outputStream.Dispose()}
    }finally{$inputStream.Dispose()}
    Assert-Hash $saved $Hash
    return $saved
}
function Copy-ToTemporary([string]$Source,[string]$Target,[string]$Hash) {
    $temporary=New-Temporary $Target
    try {
        Assert-Hash $Source $Hash
        $inputStream=[IO.File]::Open($Source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try{$inputStream.CopyTo($temporary.stream);$temporary.stream.Flush($true)}finally{$inputStream.Dispose()}
    }finally{$temporary.stream.Dispose()}
    Assert-Hash $temporary.path $Hash
    return $temporary.path
}
try {
    Ensure-Directory $current
    Ensure-Directory $transaction
    foreach($relative in $paths) {
        $target=Safe-Path $current $relative
        $before=$expected[$relative]
        $after=if($new.ContainsKey($relative)){$new[$relative]}else{$null}
        Assert-Hash $target $before
        if($before -eq $after){continue}
        $saved=Save-Original $relative $target $before
        if($after) {
            $temporary=Copy-ToTemporary (Safe-Path $stage $relative) $target $after
            Assert-Hash $target $before
            [IO.File]::Move($temporary,$target,[bool]$before)
        }else{Assert-Hash $target $before;[IO.File]::Delete($target)}
        # A failed move has changed no target and must never block earlier rollback.
        $changed.Add(@{relative=$relative;target=$target;before=$before;after=$after;saved=$saved})
    }
    $savedManifest=Save-Original $manifestRelative $previousManifest $manifestHash
    $record=@{schemaVersion=1;updatedAt=[DateTime]::UtcNow.ToString('o');files=@($new.Keys | Sort-Object | ForEach-Object {@{path=$_;sha256=$new[$_]}})}
    $temporary=New-Temporary $previousManifest
    try {
        $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($record | ConvertTo-Json -Depth 5))
        $temporary.stream.Write($bytes,0,$bytes.Length);$temporary.stream.Flush($true)
    }finally{$temporary.stream.Dispose()}
    $newManifestHash=File-Hash $temporary.path
    Assert-Hash $previousManifest $manifestHash
    [IO.File]::Move($temporary.path,$previousManifest,[bool]$manifestHash)
    $changed.Add(@{relative=$manifestRelative;target=$previousManifest;before=$manifestHash;after=$newManifestHash;saved=$savedManifest})
}catch {
    $errorRecord=$_
    $rollbackErrors=[Collections.Generic.List[string]]::new()
    for($i=$changed.Count-1;$i -ge 0;$i--) {
        $change=$changed[$i]
        try {
            Assert-Hash $change.target $change.after
            if($change.before) {
                $temporary=Copy-ToTemporary $change.saved $change.target $change.before
                Assert-Hash $change.target $change.after
                [IO.File]::Move($temporary,$change.target,[bool]$change.after)
            }else{[IO.File]::Delete($change.target)}
        }catch{$rollbackErrors.Add($change.relative+': '+$_.Exception.Message)}
    }
    if($rollbackErrors.Count){throw "Update failed: $($errorRecord.Exception.Message). Rollback could not restore $($rollbackErrors -join '; '). Original bytes retained at $transaction"}
    throw $errorRecord
}finally {
    foreach($temporary in $temporaryFiles){if(Test-Path -LiteralPath $temporary){Assert-OrdinaryPath $temporary;[IO.File]::Delete($temporary)}}
    # Remove only empty directories created by this attempt, never user reports.
    for($i=$createdDirectories.Count-1;$i -ge 0;$i--) {
        $directory=$createdDirectories[$i]
        if((Test-Path -LiteralPath $directory -PathType Container) -and -not @(Get-ChildItem -LiteralPath $directory -Force).Count){
            Assert-OrdinaryPath $directory;[IO.Directory]::Delete($directory)
        }
    }
}
