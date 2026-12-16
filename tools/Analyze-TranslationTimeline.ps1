#requires -Version 5.1

<#
.SYNOPSIS
    Offline analysis for Live Translator translation-timeline JSONL files.

.DESCRIPTION
    Reads translation-timeline.jsonl together with an older rotated
    translation-timeline.1.jsonl (and the legacy translation-timeline.jsonl.1
    spelling), tolerates malformed lines, correlates sentence events by
    traceId, bridgeMessageId, and then textId, and reports:

      * session summaries;
      * per-sentence end-to-end latency;
      * queue/provider/cache/hot-load P50, P95, and maximum latency;
      * MachineDraft -> CodexFinal upgrades;
      * focus reanchors and queue cancellations;
      * error and unbound rates;
      * slow-sentence details.

    The report never emits raw translation or detail fields. Source text is
    truncated and common credential shapes are redacted before display.

.PARAMETER Path
    A timeline file or a directory containing translation-timeline.jsonl.

.PARAMETER OutputFormat
    Text (default), Json, or Object.

.PARAMETER SlowThresholdMs
    Minimum end-to-end latency included in the slow-sentence table.

.PARAMETER TopSlow
    Maximum number of slow sentences included in the slow-sentence table.

.PARAMETER SessionId
    Optional exact session ID filter.

.PARAMETER NoRotated
    Read only the requested/current file and skip rotated files.

.EXAMPLE
    .\tools\Analyze-TranslationTimeline.ps1 -Path 'D:\Game\LiveTranslatorData'

.EXAMPLE
    .\tools\Analyze-TranslationTimeline.ps1 -Path '.\translation-timeline.jsonl' -OutputFormat Json
#>

[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Path = '.\translation-timeline.jsonl',

    [ValidateSet('Text', 'Json', 'Object')]
    [string]$OutputFormat = 'Text',

    [ValidateRange(0, 86400000)]
    [long]$SlowThresholdMs = 2000,

    [ValidateRange(1, 1000)]
    [int]$TopSlow = 20,

    [string]$SessionId,

    [switch]$NoRotated
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-PropertyValueInsensitive {
    param(
        [AllowNull()]
        [object]$InputObject,
        [Parameter(Mandatory = $true)]
        [string]$Name
    )

    if ($null -eq $InputObject) {
        return $null
    }

    if ($InputObject -is [System.Collections.IDictionary]) {
        foreach ($key in $InputObject.Keys) {
            if ([string]::Equals([string]$key, $Name, [StringComparison]::OrdinalIgnoreCase)) {
                return $InputObject[$key]
            }
        }
        return $null
    }

    foreach ($property in $InputObject.PSObject.Properties) {
        if ([string]::Equals($property.Name, $Name, [StringComparison]::OrdinalIgnoreCase)) {
            return $property.Value
        }
    }

    return $null
}

function Get-AnyValue {
    param(
        [AllowNull()]
        [object]$InputObject,
        [Parameter(Mandatory = $true)]
        [string[]]$Names
    )

    foreach ($name in $Names) {
        $value = Get-PropertyValueInsensitive -InputObject $InputObject -Name $name
        if ($null -ne $value) {
            return $value
        }
    }

    # The v1 schema is flat. These containers make the reader tolerant of
    # early prototypes without recursively exposing arbitrary fields.
    foreach ($containerName in @('data', 'payload', 'contextData', 'metrics', 'timing', 'item')) {
        $container = Get-PropertyValueInsensitive -InputObject $InputObject -Name $containerName
        if ($null -eq $container) {
            continue
        }
        foreach ($name in $Names) {
            $value = Get-PropertyValueInsensitive -InputObject $container -Name $name
            if ($null -ne $value) {
                return $value
            }
        }
    }

    return $null
}

function Convert-ToInt64OrNull {
    param([AllowNull()][object]$Value)

    if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string]$Value)) {
        return $null
    }

    [long]$number = 0
    if ([long]::TryParse(
            [string]$Value,
            [Globalization.NumberStyles]::Integer,
            [Globalization.CultureInfo]::InvariantCulture,
            [ref]$number)) {
        return $number
    }

    return $null
}

function Convert-ToDoubleOrNull {
    param([AllowNull()][object]$Value)

    if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string]$Value)) {
        return $null
    }

    [double]$number = 0
    if ([double]::TryParse(
            [string]$Value,
            [Globalization.NumberStyles]::Float,
            [Globalization.CultureInfo]::InvariantCulture,
            [ref]$number)) {
        return $number
    }

    return $null
}

function Convert-ToTimestamp {
    param([AllowNull()][object]$Value)

    if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string]$Value)) {
        return $null
    }

    # PowerShell 7 converts ISO JSON strings to DateTime automatically, while
    # Windows PowerShell 5.1 leaves them as strings. Preserve Kind and subsecond
    # precision when the conversion has already happened.
    if ($Value -is [DateTimeOffset]) {
        $utc = ([DateTimeOffset]$Value).ToUniversalTime()
        return [pscustomobject]@{
            UnixMs = $utc.ToUnixTimeMilliseconds()
            IsoUtc = $utc.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        }
    }
    if ($Value -is [DateTime]) {
        $dateTime = [DateTime]$Value
        if ($dateTime.Kind -eq [DateTimeKind]::Unspecified) {
            $dateTime = [DateTime]::SpecifyKind($dateTime, [DateTimeKind]::Utc)
        }
        $utc = ([DateTimeOffset]$dateTime).ToUniversalTime()
        return [pscustomobject]@{
            UnixMs = $utc.ToUnixTimeMilliseconds()
            IsoUtc = $utc.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        }
    }

    [DateTimeOffset]$timestamp = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse(
            [string]$Value,
            [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::RoundtripKind,
            [ref]$timestamp)) {
        $utc = $timestamp.ToUniversalTime()
        return [pscustomobject]@{
            UnixMs = $utc.ToUnixTimeMilliseconds()
            IsoUtc = $utc.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        }
    }

    return $null
}

function Normalize-Token {
    param([AllowNull()][object]$Value)

    if ($null -eq $Value) {
        return ''
    }

    return ([regex]::Replace(([string]$Value).Trim().ToLowerInvariant(), '[^a-z0-9]+', '_')).Trim('_')
}

function Protect-TextPreview {
    param(
        [AllowNull()][object]$Value,
        [int]$MaximumLength = 120
    )

    if ($null -eq $Value) {
        return ''
    }

    $text = [regex]::Replace([string]$Value, '[\x00-\x1f\x7f]+', ' ')
    $text = [regex]::Replace(
        $text,
        '(?i)\b(Bearer)\s+[A-Za-z0-9._~+\-/]+=*',
        '$1 <redacted>')
    $text = [regex]::Replace(
        $text,
        '(?i)\b(api[-_ ]?key|authorization|subscription[-_ ]?key|token|secret|password)\b(\s*[:=]\s*)[^\s,;]+',
        '$1$2<redacted>')
    $text = [regex]::Replace($text, '\b[A-Fa-f0-9]{32,128}\b', '<redacted-hex>')
    $text = [regex]::Replace($text, '\b[A-Za-z0-9_\-]{40,}\b', '<redacted-token>')
    $text = [regex]::Replace($text, '\s{2,}', ' ').Trim()

    if ($text.Length -gt $MaximumLength) {
        return $text.Substring(0, $MaximumLength - 1) + [char]0x2026
    }

    return $text
}

function Get-ShortIdentity {
    param([AllowNull()][object]$Value)

    $text = Protect-TextPreview -Value $Value -MaximumLength 72
    if ([string]::IsNullOrWhiteSpace($text)) {
        return ''
    }
    return $text
}

function Get-TextFingerprint {
    param([Parameter(Mandatory = $true)][string]$Text)

    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
        $hash = $sha.ComputeHash($bytes)
        return ([BitConverter]::ToString($hash).Replace('-', '').Substring(0, 16)).ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Resolve-TimelineFiles {
    param(
        [Parameter(Mandatory = $true)][string]$RequestedPath,
        [switch]$SkipRotated
    )

    $candidatePath = $RequestedPath
    if (Test-Path -LiteralPath $candidatePath -PathType Container) {
        $candidatePath = Join-Path $candidatePath 'translation-timeline.jsonl'
    }

    $fullPath = [IO.Path]::GetFullPath($candidatePath)
    $directory = [IO.Path]::GetDirectoryName($fullPath)
    $leaf = [IO.Path]::GetFileName($fullPath)
    if ([string]::IsNullOrWhiteSpace($directory)) {
        $directory = (Get-Location).Path
    }

    $resolved = New-Object 'System.Collections.Generic.List[object]'

    if (-not $SkipRotated -and (Test-Path -LiteralPath $directory -PathType Container)) {
        $extension = [IO.Path]::GetExtension($leaf)
        $stem = [IO.Path]::GetFileNameWithoutExtension($leaf)
        $escapedStem = [regex]::Escape($stem)
        $escapedExtension = [regex]::Escape($extension)
        $escapedLeaf = [regex]::Escape($leaf)

        $rotated = @(
            Get-ChildItem -LiteralPath $directory -File -Force -ErrorAction SilentlyContinue |
                ForEach-Object {
                    $rotation = $null
                    if ($_.Name -match ('^' + $escapedStem + '\.(?<n>\d+)' + $escapedExtension + '$')) {
                        $rotation = [int]$Matches.n
                    }
                    elseif ($_.Name -match ('^' + $escapedLeaf + '\.(?<n>\d+)$')) {
                        $rotation = [int]$Matches.n
                    }

                    if ($null -ne $rotation) {
                        [pscustomobject]@{
                            File = $_
                            Rotation = $rotation
                        }
                    }
                } |
                Sort-Object @{ Expression = { $_.Rotation }; Descending = $true },
                    @{ Expression = { $_.File.Name }; Ascending = $true }
        )

        foreach ($entry in $rotated) {
            $resolved.Add([pscustomobject]@{
                    FullName = $entry.File.FullName
                    Rotation = $entry.Rotation
                })
        }
    }

    if (Test-Path -LiteralPath $fullPath -PathType Leaf) {
        $resolved.Add([pscustomobject]@{
                FullName = $fullPath
                Rotation = 0
            })
    }

    # If the caller explicitly supplied a rotated file, read that file even
    # though it does not follow the current-file discovery branch above.
    if ($resolved.Count -eq 0 -and (Test-Path -LiteralPath $RequestedPath -PathType Leaf)) {
        $explicit = (Get-Item -LiteralPath $RequestedPath).FullName
        $resolved.Add([pscustomobject]@{
                FullName = $explicit
                Rotation = 0
            })
    }

    if ($resolved.Count -eq 0) {
        throw "No timeline file was found for '$RequestedPath'."
    }

    $seen = @{}
    return @($resolved | Where-Object {
            $key = $_.FullName.ToLowerInvariant()
            if ($seen.ContainsKey($key)) {
                return $false
            }
            $seen[$key] = $true
            return $true
        })
}

function Convert-CountsObject {
    param([AllowNull()][object]$Counts)

    $result = @{}
    if ($null -eq $Counts) {
        return $result
    }

    foreach ($property in $Counts.PSObject.Properties) {
        $number = Convert-ToInt64OrNull -Value $property.Value
        if ($null -ne $number) {
            $result[$property.Name.ToLowerInvariant()] = $number
        }
    }
    return $result
}

function Read-TimelineEvents {
    param([Parameter(Mandatory = $true)][object[]]$Files)

    $events = New-Object 'System.Collections.Generic.List[object]'
    $fileSummaries = New-Object 'System.Collections.Generic.List[object]'
    [long]$inputOrder = 0

    foreach ($file in $Files) {
        [long]$lineCount = 0
        [long]$validCount = 0
        [long]$blankCount = 0
        [long]$invalidCount = 0
        [long]$schemaWarnings = 0
        [long]$readErrors = 0

        $stream = $null
        $reader = $null
        try {
            $share = [IO.FileShare]([int][IO.FileShare]::ReadWrite -bor [int][IO.FileShare]::Delete)
            $stream = [IO.FileStream]::new(
                $file.FullName,
                [IO.FileMode]::Open,
                [IO.FileAccess]::Read,
                $share)
            $utf8 = [Text.UTF8Encoding]::new($false, $false)
            $reader = [IO.StreamReader]::new($stream, $utf8, $true)

            while (-not $reader.EndOfStream) {
                $line = $reader.ReadLine()
                $lineCount++
                if ([string]::IsNullOrWhiteSpace($line)) {
                    $blankCount++
                    continue
                }

                try {
                    $raw = $line | ConvertFrom-Json -ErrorAction Stop
                    if ($null -eq $raw -or $raw -is [Array] -or $raw -is [string]) {
                        $invalidCount++
                        continue
                    }

                    $eventName = Get-AnyValue -InputObject $raw -Names @('event', 'eventType', 'type', 'name')
                    if ([string]::IsNullOrWhiteSpace([string]$eventName)) {
                        $invalidCount++
                        continue
                    }

                    $schemaVersion = Convert-ToInt64OrNull (Get-AnyValue $raw @('schemaVersion', 'version'))
                    $timestamp = Convert-ToTimestamp (Get-AnyValue $raw @('timestampUtc', 'timestamp', 'timeUtc', 'occurredAt', 'at', 'ts'))
                    $elapsedMs = Convert-ToInt64OrNull (Get-AnyValue $raw @('elapsedMs', 'elapsed', 'monotonicMs'))
                    $sequence = Convert-ToInt64OrNull (Get-AnyValue $raw @('sequence', 'seq'))
                    $session = [string](Get-AnyValue $raw @('sessionId', 'runtimeSessionId', 'runId', 'session'))

                    if ($null -eq $schemaVersion -or $null -eq $timestamp -or
                        $null -eq $elapsedMs -or $null -eq $sequence -or
                        [string]::IsNullOrWhiteSpace($session)) {
                        $schemaWarnings++
                    }
                    if ([string]::IsNullOrWhiteSpace($session)) {
                        $session = '<missing-session>'
                    }

                    $inputOrder++
                    $timeMs = $null
                    $timestampIso = $null
                    if ($null -ne $timestamp) {
                        $timeMs = $timestamp.UnixMs
                        $timestampIso = $timestamp.IsoUtc
                    }
                    elseif ($null -ne $elapsedMs) {
                        $timeMs = $elapsedMs
                    }

                    $normalized = [pscustomobject]@{
                        SchemaVersion = $schemaVersion
                        TimestampMs = if ($null -ne $timestamp) { $timestamp.UnixMs } else { $null }
                        TimestampUtc = $timestampIso
                        ElapsedMs = $elapsedMs
                        TimeMs = $timeMs
                        Sequence = $sequence
                        InputOrder = $inputOrder
                        SessionId = $session
                        Event = [string]$eventName
                        EventKey = Normalize-Token $eventName
                        TraceId = [string](Get-AnyValue $raw @('traceId', 'correlationId', 'lookupId', 'translationId'))
                        RelatedTraceId = [string](Get-AnyValue $raw @('relatedTraceId', 'ownerTraceId', 'parentTraceId'))
                        BridgeMessageId = [string](Get-AnyValue $raw @('bridgeMessageId', 'messageId'))
                        TextId = [string](Get-AnyValue $raw @('textId', 'sourceId', 'cacheId', 'sourceHash', 'textHash'))
                        Text = [string](Get-AnyValue $raw @('text', 'sourceText', 'sourcePreview', 'textPreview'))
                        Kind = [string](Get-AnyValue $raw @('kind', 'textKind'))
                        Context = [string](Get-AnyValue $raw @('context'))
                        Source = [string](Get-AnyValue $raw @('source'))
                        Priority = [string](Get-AnyValue $raw @('priority'))
                        FocusGeneration = Convert-ToInt64OrNull (Get-AnyValue $raw @('focusGeneration', 'generation', 'queueGeneration'))
                        Ordinal = Convert-ToInt64OrNull (Get-AnyValue $raw @('ordinal', 'index', 'position'))
                        BatchNumber = Convert-ToInt64OrNull (Get-AnyValue $raw @('batchNumber', 'batchId', 'batch'))
                        Lane = Convert-ToInt64OrNull (Get-AnyValue $raw @('lane', 'channel'))
                        Provider = [string](Get-AnyValue $raw @('provider', 'providerName', 'engine'))
                        Quality = [string](Get-AnyValue $raw @('quality', 'resultQuality', 'translationQuality'))
                        CacheRevision = Convert-ToInt64OrNull (Get-AnyValue $raw @('cacheRevision', 'revision'))
                        DurationMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('durationMs', 'duration'))
                        QueueWaitMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('queueWaitMs', 'queueMs'))
                        ProviderMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('providerMs', 'providerDurationMs'))
                        CacheMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('cacheMs', 'cacheDurationMs'))
                        HotloadMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('hotloadMs', 'hotLoadMs', 'applyMs', 'bridgeMs'))
                        EndToEndMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('endToEndMs', 'e2eMs', 'totalLatencyMs'))
                        DraftToFinalMs = Convert-ToDoubleOrNull (Get-AnyValue $raw @('draftToFinalMs', 'upgradeMs', 'refinementMs'))
                        Outcome = [string](Get-AnyValue $raw @('outcome', 'status', 'result'))
                        DetailToken = Normalize-Token (([string](Get-AnyValue $raw @('detail', 'reason', 'errorCode'))) + ' ' + ([string](Get-AnyValue $raw @('outcome', 'status', 'result'))))
                        Counts = Convert-CountsObject (Get-AnyValue $raw @('counts'))
                        FileName = [IO.Path]::GetFileName($file.FullName)
                        LineNumber = $lineCount
                    }

                    $events.Add($normalized)
                    $validCount++
                }
                catch {
                    # Deliberately do not print the malformed line or parser
                    # exception: either may contain source text or credentials.
                    $invalidCount++
                }
            }
        }
        catch {
            $readErrors++
        }
        finally {
            if ($null -ne $reader) {
                $reader.Dispose()
            }
            elseif ($null -ne $stream) {
                $stream.Dispose()
            }
        }

        $fileSummaries.Add([pscustomobject]@{
                File = $file.FullName
                Rotation = $file.Rotation
                Lines = $lineCount
                ValidEvents = $validCount
                InvalidLines = $invalidCount
                BlankLines = $blankCount
                SchemaWarnings = $schemaWarnings
                ReadErrors = $readErrors
            })
    }

    return [pscustomobject]@{
        Events = $events.ToArray()
        Files = $fileSummaries.ToArray()
    }
}

function Get-QualityKey {
    param([AllowNull()][object]$Value)

    $token = Normalize-Token $Value
    if ($token -match 'machine.*draft|draft|azure|microsoft') {
        return 'draft'
    }
    if ($token -match 'codex.*final|final|refin|polish') {
        return 'final'
    }
    if ([string]::IsNullOrWhiteSpace($token)) {
        return 'unknown'
    }
    return $token
}

function Set-FirstValue {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Record,
        [Parameter(Mandatory = $true)][string]$Name,
        [AllowNull()][object]$Value
    )

    if ($null -ne $Value -and $null -eq $Record[$Name]) {
        $Record[$Name] = $Value
    }
}

function Add-Number {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][System.Collections.Generic.List[double]]$List,
        [AllowNull()][object]$Value
    )

    if ($null -eq $Value) {
        return
    }
    $number = Convert-ToDoubleOrNull $Value
    if ($null -ne $number -and $number -ge 0) {
        $List.Add($number)
    }
}

function New-TraceRecord {
    param(
        [Parameter(Mandatory = $true)][string]$Session,
        [Parameter(Mandatory = $true)][string]$Key
    )

    return @{
        Key = $Key
        SessionId = $Session
        TraceId = ''
        RelatedTraceId = ''
        BridgeMessageId = ''
        TextId = ''
        Text = ''
        Kind = ''
        Priority = ''
        FocusGeneration = $null
        Ordinal = $null
        EventCount = 0
        FirstSeenMs = $null
        FirstSeenUtc = $null
        CaptureMs = $null
        CaptureUtc = $null
        RequestReceivedMs = $null
        RequestReceivedUtc = $null
        QueueStartMs = $null
        QueueEndMs = $null
        ProviderStartMs = $null
        LastProviderStartMs = $null
        FirstProviderResultMs = $null
        DraftProviderResultMs = $null
        FinalProviderResultMs = $null
        FirstCacheMs = $null
        DraftCacheMs = $null
        FinalCacheMs = $null
        FirstSentMs = $null
        LastSentMs = $null
        LatestSentQuality = 'unknown'
        SentByQuality = @{}
        FirstAckMs = $null
        FirstAppliedMs = $null
        DraftAppliedMs = $null
        FinalAppliedMs = $null
        LastOutcome = ''
        AppliedCount = 0L
        UnboundCount = 0L
        FailedCount = 0L
        Cancelled = $false
        ReanchorCancelled = $false
        Error = $false
        QueueDurations = [System.Collections.Generic.List[double]]::new()
        ProviderDurations = [System.Collections.Generic.List[double]]::new()
        CacheDurations = [System.Collections.Generic.List[double]]::new()
        HotloadDurations = [System.Collections.Generic.List[double]]::new()
        EndToEndDurations = [System.Collections.Generic.List[double]]::new()
        DraftFinalDurations = [System.Collections.Generic.List[double]]::new()
    }
}

function Merge-TraceRecords {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Target,
        [Parameter(Mandatory = $true)][hashtable]$Source
    )

    foreach ($name in @('TraceId', 'RelatedTraceId', 'BridgeMessageId', 'TextId', 'Text', 'Kind', 'Priority')) {
        if ([string]::IsNullOrWhiteSpace([string]$Target[$name]) -and
            -not [string]::IsNullOrWhiteSpace([string]$Source[$name])) {
            $Target[$name] = $Source[$name]
        }
    }
    foreach ($name in @('FocusGeneration', 'Ordinal')) {
        if ($null -eq $Target[$name] -and $null -ne $Source[$name]) {
            $Target[$name] = $Source[$name]
        }
    }

    foreach ($name in @(
            'FirstSeenMs', 'CaptureMs', 'RequestReceivedMs', 'QueueStartMs',
            'QueueEndMs', 'ProviderStartMs', 'FirstProviderResultMs',
            'DraftProviderResultMs', 'FinalProviderResultMs', 'FirstCacheMs',
            'DraftCacheMs', 'FinalCacheMs', 'FirstSentMs', 'FirstAckMs',
            'FirstAppliedMs', 'DraftAppliedMs', 'FinalAppliedMs')) {
        if ($null -ne $Source[$name] -and
            ($null -eq $Target[$name] -or [double]$Source[$name] -lt [double]$Target[$name])) {
            $Target[$name] = $Source[$name]
        }
    }
    foreach ($name in @('LastProviderStartMs', 'LastSentMs')) {
        if ($null -ne $Source[$name] -and
            ($null -eq $Target[$name] -or [double]$Source[$name] -gt [double]$Target[$name])) {
            $Target[$name] = $Source[$name]
        }
    }
    foreach ($pair in @(
            @('FirstSeenMs', 'FirstSeenUtc'),
            @('CaptureMs', 'CaptureUtc'),
            @('RequestReceivedMs', 'RequestReceivedUtc'))) {
        if ($null -ne $Source[$pair[0]] -and $Target[$pair[0]] -eq $Source[$pair[0]]) {
            $Target[$pair[1]] = $Source[$pair[1]]
        }
    }

    foreach ($name in @('AppliedCount', 'UnboundCount', 'FailedCount', 'EventCount')) {
        $Target[$name] = [long]$Target[$name] + [long]$Source[$name]
    }
    foreach ($name in @('Cancelled', 'ReanchorCancelled', 'Error')) {
        $Target[$name] = [bool]$Target[$name] -or [bool]$Source[$name]
    }
    if ([string]::IsNullOrWhiteSpace([string]$Target.LastOutcome) -and
        -not [string]::IsNullOrWhiteSpace([string]$Source.LastOutcome)) {
        $Target.LastOutcome = $Source.LastOutcome
    }
    if ($Target.LatestSentQuality -eq 'unknown' -and $Source.LatestSentQuality -ne 'unknown') {
        $Target.LatestSentQuality = $Source.LatestSentQuality
    }

    foreach ($name in @(
            'QueueDurations', 'ProviderDurations', 'CacheDurations',
            'HotloadDurations', 'EndToEndDurations', 'DraftFinalDurations')) {
        foreach ($value in $Source[$name]) {
            $Target[$name].Add([double]$value)
        }
    }
    foreach ($key in $Source.SentByQuality.Keys) {
        if (-not $Target.SentByQuality.ContainsKey($key) -or
            [double]$Source.SentByQuality[$key] -lt [double]$Target.SentByQuality[$key]) {
            $Target.SentByQuality[$key] = $Source.SentByQuality[$key]
        }
    }
}

function Get-CountOrDefault {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Counts,
        [Parameter(Mandatory = $true)][string]$Name,
        [long]$Default = 0
    )

    if ($Counts.ContainsKey($Name)) {
        return [long]$Counts[$Name]
    }
    return $Default
}

function Get-FirstNumber {
    param([Parameter(Mandatory = $true)][AllowEmptyCollection()][System.Collections.Generic.List[double]]$Values)

    if ($Values.Count -eq 0) {
        return $null
    }
    return $Values[0]
}

function Get-DifferenceOrNull {
    param(
        [AllowNull()][object]$End,
        [AllowNull()][object]$Start
    )

    if ($null -eq $End -or $null -eq $Start) {
        return $null
    }
    $difference = [double]$End - [double]$Start
    if ($difference -lt 0) {
        return $null
    }
    return $difference
}

function Convert-ToSentenceRows {
    param([Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Events)

    $records = @{}
    $textToTrace = @{}

    foreach ($event in $Events) {
        $traceId = $event.TraceId
        $relatedTraceId = $event.RelatedTraceId
        $bridgeMessageId = $event.BridgeMessageId
        $textId = $event.TextId
        $identity = ''
        $identityKind = ''

        if (-not [string]::IsNullOrWhiteSpace($traceId)) {
            $identity = 'trace:' + $traceId
            $identityKind = 'traceId'
        }
        elseif (-not [string]::IsNullOrWhiteSpace($bridgeMessageId)) {
            $identity = 'bridge:' + $bridgeMessageId
            $identityKind = 'bridgeMessageId'
        }
        elseif (-not [string]::IsNullOrWhiteSpace($textId)) {
            $mapKey = $event.SessionId + [char]0x1f + $textId
            # A new bridge capture starts a new occurrence even when the same
            # exact text was translated earlier in the session. Its following
            # request_received event will bind this temporary record to the new
            # traceId.
            if ($event.EventKey -ne 'capture' -and $textToTrace.ContainsKey($mapKey)) {
                $identity = $textToTrace[$mapKey]
                $identityKind = 'mappedTextId'
            }
            else {
                $identity = 'text:' + $textId
                $identityKind = 'textId'
            }
        }
        elseif (-not [string]::IsNullOrWhiteSpace($event.Text)) {
            $identity = 'hash:' + (Get-TextFingerprint $event.Text)
            $identityKind = 'textHashFallback'
        }
        else {
            continue
        }

        if ($identityKind -eq 'mappedTextId') {
            $recordKey = $identity
        }
        else {
            $recordKey = $event.SessionId + [char]0x1f + $identity
        }

        # Bridge capture is intentionally recorded before the coordinator
        # creates a traceId. A later sent/ack event carries both identities;
        # migrate that bridge record (or the older textId fallback) so capture
        # -> game ACK remains one true end-to-end measurement.
        if (-not [string]::IsNullOrWhiteSpace($traceId) -and
            -not [string]::IsNullOrWhiteSpace($bridgeMessageId)) {
            $bridgeFallbackKey = $event.SessionId + [char]0x1f + 'bridge:' + $bridgeMessageId
            if ($bridgeFallbackKey -ne $recordKey -and $records.ContainsKey($bridgeFallbackKey)) {
                $bridgeFallback = $records[$bridgeFallbackKey]
                if ($records.ContainsKey($recordKey)) {
                    Merge-TraceRecords -Target $records[$recordKey] -Source $bridgeFallback
                }
                else {
                    $bridgeFallback.Key = $recordKey
                    $records[$recordKey] = $bridgeFallback
                }
                $records.Remove($bridgeFallbackKey)
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($traceId) -and
            -not [string]::IsNullOrWhiteSpace($textId)) {
            $fallbackKey = $event.SessionId + [char]0x1f + 'text:' + $textId
            if ($fallbackKey -ne $recordKey -and $records.ContainsKey($fallbackKey)) {
                $fallback = $records[$fallbackKey]
                if ($records.ContainsKey($recordKey)) {
                    Merge-TraceRecords -Target $records[$recordKey] -Source $fallback
                }
                else {
                    $fallback.Key = $recordKey
                    $records[$recordKey] = $fallback
                }
                $records.Remove($fallbackKey)
            }
        }

        if (-not $records.ContainsKey($recordKey)) {
            $records[$recordKey] = New-TraceRecord -Session $event.SessionId -Key $recordKey
        }
        $record = $records[$recordKey]

        if (-not [string]::IsNullOrWhiteSpace($traceId) -and
            -not [string]::IsNullOrWhiteSpace($textId)) {
            $mapKey = $event.SessionId + [char]0x1f + $textId
            $textToTrace[$mapKey] = $recordKey
        }

        if ([string]::IsNullOrWhiteSpace($record.TraceId) -and -not [string]::IsNullOrWhiteSpace($traceId)) {
            $record.TraceId = $traceId
        }
        if ([string]::IsNullOrWhiteSpace($record.RelatedTraceId) -and -not [string]::IsNullOrWhiteSpace($relatedTraceId)) {
            $record.RelatedTraceId = $relatedTraceId
        }
        if ([string]::IsNullOrWhiteSpace($record.BridgeMessageId) -and -not [string]::IsNullOrWhiteSpace($bridgeMessageId)) {
            $record.BridgeMessageId = $bridgeMessageId
        }
        if ([string]::IsNullOrWhiteSpace($record.TextId) -and -not [string]::IsNullOrWhiteSpace($textId)) {
            $record.TextId = $textId
        }
        if ([string]::IsNullOrWhiteSpace($record.Text) -and -not [string]::IsNullOrWhiteSpace($event.Text)) {
            $record.Text = $event.Text
        }
        if ([string]::IsNullOrWhiteSpace($record.Kind) -and -not [string]::IsNullOrWhiteSpace($event.Kind)) {
            $record.Kind = $event.Kind
        }
        if ([string]::IsNullOrWhiteSpace($record.Priority) -and -not [string]::IsNullOrWhiteSpace($event.Priority)) {
            $record.Priority = $event.Priority
        }
        Set-FirstValue $record 'FocusGeneration' $event.FocusGeneration
        Set-FirstValue $record 'Ordinal' $event.Ordinal
        Set-FirstValue $record 'FirstSeenMs' $event.TimeMs
        Set-FirstValue $record 'FirstSeenUtc' $event.TimestampUtc
        $record.EventCount++

        Add-Number $record.QueueDurations $event.QueueWaitMs
        Add-Number $record.ProviderDurations $event.ProviderMs
        Add-Number $record.CacheDurations $event.CacheMs
        Add-Number $record.HotloadDurations $event.HotloadMs
        Add-Number $record.EndToEndDurations $event.EndToEndMs
        Add-Number $record.DraftFinalDurations $event.DraftToFinalMs

        $quality = Get-QualityKey $event.Quality
        $eventKey = $event.EventKey
        $timeMs = $event.TimeMs

        switch ($eventKey) {
            'capture' {
                Set-FirstValue $record 'CaptureMs' $timeMs
                Set-FirstValue $record 'CaptureUtc' $event.TimestampUtc
            }
            'request_received' {
                Set-FirstValue $record 'RequestReceivedMs' $timeMs
                Set-FirstValue $record 'RequestReceivedUtc' $event.TimestampUtc
            }
            'queue_enqueued' {
                Set-FirstValue $record 'QueueStartMs' $timeMs
            }
            'queue_joined' {
                Set-FirstValue $record 'QueueStartMs' $timeMs
            }
            'queue_dequeued' {
                Set-FirstValue $record 'QueueEndMs' $timeMs
                if ($null -ne $event.DurationMs -and $null -eq $event.QueueWaitMs) {
                    Add-Number $record.QueueDurations $event.DurationMs
                }
            }
            'queue_cancelled' {
                $cancelOutcome = Normalize-Token $event.Outcome
                if ([string]::IsNullOrWhiteSpace($cancelOutcome)) {
                    $cancelOutcome = 'cancelled'
                }
                $record.LastOutcome = $cancelOutcome
                if ($cancelOutcome -notmatch 'demot|preserv|background') {
                    $record.Cancelled = $true
                }
                if ($event.DetailToken -match 'reanchor|focus|generation|obsolete|stale|seek') {
                    $record.ReanchorCancelled = $true
                }
            }
            'provider_request_start' {
                Set-FirstValue $record 'ProviderStartMs' $timeMs
                $record.LastProviderStartMs = $timeMs
            }
            'provider_item_result' {
                Set-FirstValue $record 'FirstProviderResultMs' $timeMs
                $resultOutcome = Normalize-Token $event.Outcome
                if ($resultOutcome -notmatch 'reject|ignore|placeholder|damage|invalid|fail|error') {
                    if ($quality -eq 'draft') {
                        Set-FirstValue $record 'DraftProviderResultMs' $timeMs
                    }
                    elseif ($quality -eq 'final') {
                        Set-FirstValue $record 'FinalProviderResultMs' $timeMs
                    }
                }
                if ($null -ne $event.DurationMs -and $null -eq $event.ProviderMs) {
                    Add-Number $record.ProviderDurations $event.DurationMs
                }
            }
            'provider_request_complete' {
                if ($null -ne $event.DurationMs -and $null -eq $event.ProviderMs) {
                    Add-Number $record.ProviderDurations $event.DurationMs
                }
            }
            'provider_error' {
                $record.Error = $true
                $record.LastOutcome = 'provider_error'
            }
            'cache_publish' {
                Set-FirstValue $record 'FirstCacheMs' $timeMs
                $publishOutcome = Normalize-Token $event.Outcome
                if ($publishOutcome -notmatch 'reject|placeholder|damage|invalid|fail|error') {
                    if ($quality -eq 'draft') {
                        Set-FirstValue $record 'DraftCacheMs' $timeMs
                    }
                    elseif ($quality -eq 'final') {
                        Set-FirstValue $record 'FinalCacheMs' $timeMs
                    }
                }
            }
            'cache_flush' {
                # cache_flush is session/batch persistence and is not part of
                # an individual provider-result -> cache-publish latency.
            }
            'cache_hit' {
                Set-FirstValue $record 'FirstCacheMs' $timeMs
                if ($quality -eq 'draft') {
                    Set-FirstValue $record 'DraftCacheMs' $timeMs
                }
                elseif ($quality -eq 'final') {
                    Set-FirstValue $record 'FinalCacheMs' $timeMs
                }
                if ($null -ne $event.DurationMs -and $null -eq $event.CacheMs) {
                    Add-Number $record.CacheDurations $event.DurationMs
                }
            }
            'translation_sent' {
                Set-FirstValue $record 'FirstSentMs' $timeMs
                $record.LastSentMs = $timeMs
                $record.LatestSentQuality = $quality
                if (-not $record.SentByQuality.ContainsKey($quality)) {
                    $record.SentByQuality[$quality] = $timeMs
                }
            }
            'translation_ack' {
                Set-FirstValue $record 'FirstAckMs' $timeMs
                $ackQuality = $quality
                if ($ackQuality -eq 'unknown') {
                    $ackQuality = $record.LatestSentQuality
                }
                $outcome = Normalize-Token $event.Outcome
                if ([string]::IsNullOrWhiteSpace($outcome)) {
                    $outcome = 'unknown'
                }
                $record.LastOutcome = $outcome

                $applied = Get-CountOrDefault $event.Counts 'applied' 0
                $unbound = Get-CountOrDefault $event.Counts 'unbound' 0
                $failed = Get-CountOrDefault $event.Counts 'failed' 0
                if ($applied + $unbound + $failed -eq 0) {
                    switch ($outcome) {
                        'applied' { $applied = 1 }
                        'unbound' { $unbound = 1 }
                        'failed' { $failed = 1 }
                    }
                }
                $record.AppliedCount += $applied
                $record.UnboundCount += $unbound
                $record.FailedCount += $failed

                if ($applied -gt 0 -or $outcome -eq 'applied') {
                    Set-FirstValue $record 'FirstAppliedMs' $timeMs
                    if ($ackQuality -eq 'draft') {
                        Set-FirstValue $record 'DraftAppliedMs' $timeMs
                    }
                    elseif ($ackQuality -eq 'final') {
                        Set-FirstValue $record 'FinalAppliedMs' $timeMs
                    }
                    if ($event.Counts.ContainsKey('endtoendms')) {
                        Add-Number $record.EndToEndDurations $event.Counts['endtoendms']
                    }
                }
                if ($failed -gt 0 -or $outcome -eq 'failed') {
                    $record.Error = $true
                }

                if ($null -ne $event.DurationMs -and $null -eq $event.HotloadMs) {
                    Add-Number $record.HotloadDurations $event.DurationMs
                }
                elseif ($null -eq $event.HotloadMs) {
                    $sentTime = $null
                    if ($record.SentByQuality.ContainsKey($ackQuality)) {
                        $sentTime = $record.SentByQuality[$ackQuality]
                    }
                    elseif ($null -ne $record.LastSentMs) {
                        $sentTime = $record.LastSentMs
                    }
                    Add-Number $record.HotloadDurations (Get-DifferenceOrNull $timeMs $sentTime)
                }
            }
            'translation_failed' {
                $record.Error = $true
                $record.FailedCount++
                $record.LastOutcome = 'failed'
            }
            'error' {
                $record.Error = $true
                $record.LastOutcome = 'error'
            }
            default {
                # Compatible aliases used by pre-v1 instrumentation drafts.
                if ($eventKey -match '^(text_)?captur(ed|e)$|visible_text|text_seen|screen_text') {
                    Set-FirstValue $record 'CaptureMs' $timeMs
                    Set-FirstValue $record 'CaptureUtc' $event.TimestampUtc
                }
                elseif ($eventKey -match 'queue.*(enqueue|enter)|^queued$') {
                    Set-FirstValue $record 'QueueStartMs' $timeMs
                }
                elseif ($eventKey -match 'queue.*(dequeue|leave)') {
                    Set-FirstValue $record 'QueueEndMs' $timeMs
                }
                elseif ($eventKey -match 'provider.*(start|submit|dispatch)|translation_started') {
                    Set-FirstValue $record 'ProviderStartMs' $timeMs
                    $record.LastProviderStartMs = $timeMs
                }
                elseif ($eventKey -match 'provider.*(result|complete)|draft_emitted|final_emitted') {
                    Set-FirstValue $record 'FirstProviderResultMs' $timeMs
                    if ($quality -eq 'draft') { Set-FirstValue $record 'DraftProviderResultMs' $timeMs }
                    if ($quality -eq 'final') { Set-FirstValue $record 'FinalProviderResultMs' $timeMs }
                    Add-Number $record.ProviderDurations $event.DurationMs
                }
                elseif ($eventKey -match 'cache.*(publish|write|commit|update)') {
                    Set-FirstValue $record 'FirstCacheMs' $timeMs
                    if ($quality -eq 'draft') { Set-FirstValue $record 'DraftCacheMs' $timeMs }
                    if ($quality -eq 'final') { Set-FirstValue $record 'FinalCacheMs' $timeMs }
                    Add-Number $record.CacheDurations $event.DurationMs
                }
                elseif ($eventKey -match '(translation|hotload|bridge).*(sent|deliver)') {
                    Set-FirstValue $record 'FirstSentMs' $timeMs
                    $record.LastSentMs = $timeMs
                    $record.LatestSentQuality = $quality
                    if (-not $record.SentByQuality.ContainsKey($quality)) {
                        $record.SentByQuality[$quality] = $timeMs
                    }
                }
                elseif ($eventKey -match '(translation|hotload|apply).*(ack|applied)') {
                    Set-FirstValue $record 'FirstAckMs' $timeMs
                    Set-FirstValue $record 'FirstAppliedMs' $timeMs
                    $record.AppliedCount++
                    $record.LastOutcome = 'applied'
                }
                elseif ($eventKey -match 'cancel|stale|obsolete') {
                    $record.Cancelled = $true
                    $record.LastOutcome = 'cancelled'
                    if (($eventKey + '_' + $event.DetailToken) -match 'reanchor|focus|generation|obsolete|stale|seek') {
                        $record.ReanchorCancelled = $true
                    }
                }
                elseif ($eventKey -match 'error|fail|exception|timeout') {
                    $record.Error = $true
                    $record.LastOutcome = 'error'
                }
            }
        }
    }

    $rows = New-Object 'System.Collections.Generic.List[object]'
    foreach ($record in $records.Values) {
        $hasLifecycle = $null -ne $record.CaptureMs -or
            $null -ne $record.RequestReceivedMs -or
            $null -ne $record.QueueStartMs -or
            $null -ne $record.QueueEndMs -or
            $null -ne $record.ProviderStartMs -or
            $null -ne $record.FirstProviderResultMs -or
            $null -ne $record.FirstCacheMs -or
            $null -ne $record.FirstSentMs -or
            $null -ne $record.FirstAckMs -or
            $record.Cancelled -or $record.Error
        if (-not $hasLifecycle) {
            continue
        }

        $queueMs = Get-FirstNumber $record.QueueDurations
        if ($null -eq $queueMs) {
            $queueEnd = $record.QueueEndMs
            if ($null -eq $queueEnd) { $queueEnd = $record.ProviderStartMs }
            $queueMs = Get-DifferenceOrNull $queueEnd $record.QueueStartMs
        }

        $providerMs = Get-FirstNumber $record.ProviderDurations
        if ($null -eq $providerMs) {
            $providerMs = Get-DifferenceOrNull $record.FirstProviderResultMs $record.ProviderStartMs
        }

        $cacheStageSamples = [System.Collections.Generic.List[double]]::new()
        foreach ($value in $record.CacheDurations) {
            Add-Number $cacheStageSamples $value
        }
        Add-Number $cacheStageSamples (Get-DifferenceOrNull $record.DraftCacheMs $record.DraftProviderResultMs)
        Add-Number $cacheStageSamples (Get-DifferenceOrNull $record.FinalCacheMs $record.FinalProviderResultMs)
        if ($cacheStageSamples.Count -eq 0) {
            Add-Number $cacheStageSamples (Get-DifferenceOrNull $record.FirstCacheMs $record.FirstProviderResultMs)
        }
        $cacheMs = Get-FirstNumber $cacheStageSamples

        $hotloadMs = Get-FirstNumber $record.HotloadDurations
        if ($null -eq $hotloadMs) {
            $hotloadMs = Get-DifferenceOrNull $record.FirstAckMs $record.FirstSentMs
        }

        $endStartMs = $record.CaptureMs
        $endStartUtc = $record.CaptureUtc
        $endStartBasis = 'capture'
        if ($null -eq $endStartMs) {
            $endStartMs = $record.RequestReceivedMs
            $endStartUtc = $record.RequestReceivedUtc
            $endStartBasis = 'request_received'
        }
        if ($null -eq $endStartMs) {
            $endStartBasis = ''
        }
        $endToEndMs = Get-DifferenceOrNull $record.FirstAppliedMs $endStartMs
        if ($null -eq $endToEndMs) {
            $endToEndMs = Get-FirstNumber $record.EndToEndDurations
        }

        $draftReady = $record.DraftCacheMs
        if ($null -eq $draftReady) { $draftReady = $record.DraftProviderResultMs }
        $finalReady = $record.FinalCacheMs
        if ($null -eq $finalReady) { $finalReady = $record.FinalProviderResultMs }
        $draftToFinalMs = Get-FirstNumber $record.DraftFinalDurations
        if ($null -eq $draftToFinalMs) {
            $draftToFinalMs = Get-DifferenceOrNull $finalReady $draftReady
        }

        $finalEndToEndMs = Get-DifferenceOrNull $record.FinalAppliedMs $endStartMs
        $outcome = $record.LastOutcome
        if ([string]::IsNullOrWhiteSpace($outcome)) {
            if ($record.Error) { $outcome = 'error' }
            elseif ($record.Cancelled) { $outcome = 'cancelled' }
            elseif ($null -ne $record.FirstAppliedMs) { $outcome = 'applied' }
            elseif ($null -ne $record.FirstCacheMs) { $outcome = 'cached' }
            elseif ($null -ne $record.FirstSentMs) { $outcome = 'sent' }
            else { $outcome = 'pending' }
        }

        $correlation = 'textHashFallback'
        if (-not [string]::IsNullOrWhiteSpace($record.TraceId)) { $correlation = 'traceId' }
        elseif (-not [string]::IsNullOrWhiteSpace($record.BridgeMessageId)) { $correlation = 'bridgeMessageId' }
        elseif (-not [string]::IsNullOrWhiteSpace($record.TextId)) { $correlation = 'textId' }

        $rows.Add([pscustomobject]@{
                SessionId = $record.SessionId
                TraceId = Get-ShortIdentity $record.TraceId
                RelatedTraceId = Get-ShortIdentity $record.RelatedTraceId
                BridgeMessageId = Get-ShortIdentity $record.BridgeMessageId
                TextId = Get-ShortIdentity $record.TextId
                Correlation = $correlation
                StartUtc = $endStartUtc
                StartBasis = $endStartBasis
                Kind = Protect-TextPreview $record.Kind 32
                Priority = Protect-TextPreview $record.Priority 32
                FocusGeneration = $record.FocusGeneration
                Ordinal = $record.Ordinal
                Outcome = $outcome
                QueueMs = if ($null -ne $queueMs) { [math]::Round($queueMs, 2) } else { $null }
                ProviderMs = if ($null -ne $providerMs) { [math]::Round($providerMs, 2) } else { $null }
                CacheMs = if ($null -ne $cacheMs) { [math]::Round($cacheMs, 2) } else { $null }
                HotloadMs = if ($null -ne $hotloadMs) { [math]::Round($hotloadMs, 2) } else { $null }
                EndToEndMs = if ($null -ne $endToEndMs) { [math]::Round($endToEndMs, 2) } else { $null }
                FinalEndToEndMs = if ($null -ne $finalEndToEndMs) { [math]::Round($finalEndToEndMs, 2) } else { $null }
                DraftToFinalMs = if ($null -ne $draftToFinalMs) { [math]::Round($draftToFinalMs, 2) } else { $null }
                HasDraft = ($null -ne $draftReady)
                HasFinal = ($null -ne $finalReady)
                AppliedCount = $record.AppliedCount
                UnboundCount = $record.UnboundCount
                FailedCount = $record.FailedCount
                Cancelled = $record.Cancelled
                ReanchorCancelled = $record.ReanchorCancelled
                Error = $record.Error
                EventCount = $record.EventCount
                TextPreview = Protect-TextPreview $record.Text 120
                QueueStageSamples = $record.QueueDurations.ToArray()
                ProviderStageSamples = $record.ProviderDurations.ToArray()
                CacheStageSamples = $cacheStageSamples.ToArray()
                HotloadStageSamples = $record.HotloadDurations.ToArray()
                SortMs = if ($null -ne $endStartMs) { $endStartMs } else { $record.FirstSeenMs }
            })
    }

    return @($rows | Sort-Object SessionId, SortMs, Ordinal, TraceId)
}

function Get-Percentile {
    param(
        [Parameter(Mandatory = $true)][double[]]$SortedValues,
        [Parameter(Mandatory = $true)][ValidateRange(0.0, 1.0)][double]$Percentile
    )

    if ($SortedValues.Count -eq 0) {
        return $null
    }
    $index = [int][math]::Ceiling($Percentile * $SortedValues.Count) - 1
    if ($index -lt 0) { $index = 0 }
    if ($index -ge $SortedValues.Count) { $index = $SortedValues.Count - 1 }
    return $SortedValues[$index]
}

function New-LatencySummary {
    param(
        [Parameter(Mandatory = $true)][string]$Stage,
        [AllowEmptyCollection()][object[]]$Values
    )

    [double[]]$numbers = @($Values | Where-Object { $null -ne $_ -and [double]$_ -ge 0 } | ForEach-Object { [double]$_ } | Sort-Object)
    if ($numbers.Count -eq 0) {
        return [pscustomobject]@{
            Stage = $Stage
            Count = 0
            P50Ms = $null
            P95Ms = $null
            MaxMs = $null
        }
    }

    return [pscustomobject]@{
        Stage = $Stage
        Count = $numbers.Count
        P50Ms = [math]::Round((Get-Percentile $numbers 0.50), 2)
        P95Ms = [math]::Round((Get-Percentile $numbers 0.95), 2)
        MaxMs = [math]::Round($numbers[-1], 2)
    }
}

function Get-StageSamples {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('Queue', 'Provider', 'Cache', 'Hotload')][string]$Stage,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Events,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$SentenceRows
    )

    $samples = [System.Collections.Generic.List[double]]::new()
    foreach ($event in $Events) {
        $value = $null
        switch ($Stage) {
            'Queue' {
                if ($null -ne $event.QueueWaitMs) {
                    $value = $event.QueueWaitMs
                }
                elseif ($event.EventKey -eq 'queue_dequeued' -and $null -ne $event.DurationMs) {
                    $value = $event.DurationMs
                }
            }
            'Provider' {
                if ($event.EventKey -eq 'provider_item_result' -or
                    $event.EventKey -match 'provider.*item.*result|draft_emitted|final_emitted') {
                    if ($null -ne $event.ProviderMs) { $value = $event.ProviderMs }
                    elseif ($null -ne $event.DurationMs) { $value = $event.DurationMs }
                }
            }
            'Cache' {
                if ($event.EventKey -eq 'cache_publish' -or
                    $event.EventKey -match 'cache.*(publish|write|commit|update)') {
                    # cache_publish.durationMs in schema v1 is request-to-result
                    # time, not cache work. Only an explicit cacheMs belongs
                    # here; otherwise use provider-result -> publish timestamps
                    # derived on the correlated trace below.
                    if ($null -ne $event.CacheMs) { $value = $event.CacheMs }
                }
            }
            'Hotload' {
                if ($event.EventKey -eq 'translation_ack' -or
                    $event.EventKey -match '(translation|hotload|apply).*(ack|applied)') {
                    if ($null -ne $event.HotloadMs) { $value = $event.HotloadMs }
                    elseif ($null -ne $event.DurationMs) { $value = $event.DurationMs }
                }
            }
        }
        Add-Number $samples $value
    }

    # Older logs may not carry durationMs on stage events. Fall back to the
    # timestamp-derived per-trace value only when no explicit samples exist.
    if ($samples.Count -eq 0) {
        foreach ($row in $SentenceRows) {
            switch ($Stage) {
                'Queue' {
                    if ($row.QueueStageSamples.Count -gt 0) {
                        foreach ($value in $row.QueueStageSamples) { Add-Number $samples $value }
                    }
                    else { Add-Number $samples $row.QueueMs }
                }
                'Provider' {
                    if ($row.ProviderStageSamples.Count -gt 0) {
                        foreach ($value in $row.ProviderStageSamples) { Add-Number $samples $value }
                    }
                    else { Add-Number $samples $row.ProviderMs }
                }
                'Cache' {
                    if ($row.CacheStageSamples.Count -gt 0) {
                        foreach ($value in $row.CacheStageSamples) { Add-Number $samples $value }
                    }
                    else { Add-Number $samples $row.CacheMs }
                }
                'Hotload' {
                    if ($row.HotloadStageSamples.Count -gt 0) {
                        foreach ($value in $row.HotloadStageSamples) { Add-Number $samples $value }
                    }
                    else { Add-Number $samples $row.HotloadMs }
                }
            }
        }
    }

    return $samples.ToArray()
}

function Get-OutcomeCounts {
    param([Parameter(Mandatory = $true)][object[]]$Events)

    [long]$applied = 0
    [long]$unbound = 0
    [long]$failed = 0
    foreach ($event in $Events | Where-Object { $_.EventKey -eq 'translation_ack' }) {
        $eventApplied = Get-CountOrDefault $event.Counts 'applied' 0
        $eventUnbound = Get-CountOrDefault $event.Counts 'unbound' 0
        $eventFailed = Get-CountOrDefault $event.Counts 'failed' 0
        if ($eventApplied + $eventUnbound + $eventFailed -eq 0) {
            switch (Normalize-Token $event.Outcome) {
                'applied' { $eventApplied = 1 }
                'unbound' { $eventUnbound = 1 }
                'failed' { $eventFailed = 1 }
            }
        }
        $applied += $eventApplied
        $unbound += $eventUnbound
        $failed += $eventFailed
    }

    return [pscustomobject]@{
        Applied = $applied
        Unbound = $unbound
        Failed = $failed
        Total = $applied + $unbound + $failed
    }
}

function Get-RatePercent {
    param(
        [long]$Numerator,
        [long]$Denominator
    )

    if ($Denominator -le 0) {
        return $null
    }
    return [math]::Round(($Numerator * 100.0) / $Denominator, 2)
}

function Format-TableBlock {
    param(
        [Parameter(Mandatory = $true)][string]$Title,
        [AllowEmptyCollection()][object[]]$Rows,
        [Parameter(Mandatory = $true)][string[]]$Properties
    )

    Write-Output ''
    Write-Output $Title
    if (@($Rows).Count -eq 0) {
        Write-Output '  (none)'
        return
    }
    $text = $Rows | Format-Table -Property $Properties -AutoSize | Out-String -Width 360
    Write-Output $text.TrimEnd()
}

$timelineFiles = Resolve-TimelineFiles -RequestedPath $Path -SkipRotated:$NoRotated
$readResult = Read-TimelineEvents -Files $timelineFiles
$events = @($readResult.Events)

# A rotation can be observed while the writer is renaming/copying. Sequence is
# unique within a session, so deduplicate overlapping snapshots safely.
$deduplicated = New-Object 'System.Collections.Generic.List[object]'
$seenSequence = @{}
[long]$duplicateEvents = 0
foreach ($event in $events) {
    if ($null -ne $event.Sequence -and -not [string]::IsNullOrWhiteSpace($event.SessionId)) {
        $sequenceKey = $event.SessionId + [char]0x1f + [string]$event.Sequence
        if ($seenSequence.ContainsKey($sequenceKey)) {
            $duplicateEvents++
            continue
        }
        $seenSequence[$sequenceKey] = $true
    }
    $deduplicated.Add($event)
}

$events = @($deduplicated | Sort-Object @{ Expression = {
                    if ($null -ne $_.TimestampMs) { $_.TimestampMs }
                    elseif ($null -ne $_.ElapsedMs) { $_.ElapsedMs }
                    else { [long]::MaxValue }
                }; Ascending = $true },
        @{ Expression = { if ($null -ne $_.Sequence) { $_.Sequence } else { [long]::MaxValue } }; Ascending = $true },
        InputOrder)

if (-not [string]::IsNullOrWhiteSpace($SessionId)) {
    $events = @($events | Where-Object { $_.SessionId -eq $SessionId })
}

$sentenceRows = @(Convert-ToSentenceRows -Events $events)
$sessionRows = New-Object 'System.Collections.Generic.List[object]'

foreach ($group in @($events | Group-Object SessionId)) {
    $sessionEvents = @($group.Group)
    $sessionSentences = @($sentenceRows | Where-Object { $_.SessionId -eq $group.Name })
    $timestamps = @($sessionEvents | Where-Object { $null -ne $_.TimestampMs } | ForEach-Object { [long]$_.TimestampMs } | Sort-Object)
    $startUtc = $null
    $endUtc = $null
    $durationMs = $null
    if ($timestamps.Count -gt 0) {
        $startUtc = [DateTimeOffset]::FromUnixTimeMilliseconds($timestamps[0]).UtcDateTime.ToString('o')
        $endUtc = [DateTimeOffset]::FromUnixTimeMilliseconds($timestamps[-1]).UtcDateTime.ToString('o')
        $durationMs = $timestamps[-1] - $timestamps[0]
    }

    $outcomes = Get-OutcomeCounts $sessionEvents
    $errorEvents = @($sessionEvents | Where-Object {
            $_.EventKey -in @('provider_error', 'translation_failed', 'error') -or
            (Normalize-Token $_.Outcome) -in @('failed', 'error')
        }).Count
    $errorTraces = @($sessionSentences | Where-Object { $_.Error }).Count
    $reanchorEvents = @($sessionEvents | Where-Object {
            $_.EventKey -eq 'focus_reanchor' -or $_.EventKey -match 'reanchor|progress_jump|seek'
        })
    $reanchorGenerations = @($reanchorEvents |
            Where-Object { $null -ne $_.FocusGeneration } |
            ForEach-Object { [long]$_.FocusGeneration } |
            Sort-Object -Unique)
    $reanchorsWithoutGeneration = @($reanchorEvents | Where-Object { $null -eq $_.FocusGeneration }).Count
    $reanchors = $reanchorGenerations.Count + $reanchorsWithoutGeneration
    $queueCancelled = @($sessionEvents | Where-Object { $_.EventKey -eq 'queue_cancelled' -or $_.EventKey -match 'queue.*cancel' }).Count
    $reanchorCancelled = @($sessionSentences | Where-Object { $_.ReanchorCancelled }).Count
    $drafts = @($sessionSentences | Where-Object { $_.HasDraft }).Count
    $finals = @($sessionSentences | Where-Object { $_.HasFinal }).Count
    $upgrades = @($sessionSentences | Where-Object { $_.HasDraft -and $_.HasFinal }).Count

    $sessionRows.Add([pscustomobject]@{
            SessionId = Get-ShortIdentity $group.Name
            StartUtc = $startUtc
            EndUtc = $endUtc
            DurationMs = $durationMs
            Events = $sessionEvents.Count
            Sentences = $sessionSentences.Count
            AppliedSentences = @($sessionSentences | Where-Object { $null -ne $_.EndToEndMs }).Count
            Drafts = $drafts
            Finals = $finals
            Upgrades = $upgrades
            UpgradePending = [math]::Max(0, $drafts - $upgrades)
            Reanchors = $reanchors
            QueueCancelled = $queueCancelled
            ReanchorCancelled = $reanchorCancelled
            ErrorEvents = $errorEvents
            ErrorTraceRatePct = Get-RatePercent $errorTraces $sessionSentences.Count
            AppliedAcks = $outcomes.Applied
            UnboundAcks = $outcomes.Unbound
            FailedAcks = $outcomes.Failed
            UnboundRatePct = Get-RatePercent $outcomes.Unbound $outcomes.Total
        })
}

$queueSamples = @(Get-StageSamples 'Queue' $events $sentenceRows)
$providerSamples = @(Get-StageSamples 'Provider' $events $sentenceRows)
$cacheSamples = @(Get-StageSamples 'Cache' $events $sentenceRows)
$hotloadSamples = @(Get-StageSamples 'Hotload' $events $sentenceRows)

$latencySummary = @(
    New-LatencySummary 'Queue' $queueSamples
    New-LatencySummary 'Provider' $providerSamples
    New-LatencySummary 'Cache' $cacheSamples
    New-LatencySummary 'Hotload' $hotloadSamples
    New-LatencySummary 'EndToEnd' @($sentenceRows | ForEach-Object { $_.EndToEndMs })
    New-LatencySummary 'DraftToFinal' @($sentenceRows | ForEach-Object { $_.DraftToFinalMs })
)

$slowSentences = @($sentenceRows |
        Where-Object { $null -ne $_.EndToEndMs -and $_.EndToEndMs -ge $SlowThresholdMs } |
        Sort-Object EndToEndMs -Descending |
        Select-Object -First $TopSlow)

$parseSummary = [pscustomobject]@{
    Files = @($readResult.Files).Count
    Lines = (@($readResult.Files | Measure-Object Lines -Sum).Sum)
    ValidEventsBeforeDeduplication = (@($readResult.Files | Measure-Object ValidEvents -Sum).Sum)
    DuplicateEvents = $duplicateEvents
    Events = $events.Count
    InvalidLines = (@($readResult.Files | Measure-Object InvalidLines -Sum).Sum)
    BlankLines = (@($readResult.Files | Measure-Object BlankLines -Sum).Sum)
    SchemaWarnings = (@($readResult.Files | Measure-Object SchemaWarnings -Sum).Sum)
    ReadErrors = (@($readResult.Files | Measure-Object ReadErrors -Sum).Sum)
}

$publicSentenceRows = @($sentenceRows | Select-Object SessionId, TraceId, RelatedTraceId, BridgeMessageId, TextId, Correlation,
        StartUtc, StartBasis, Kind, Priority, FocusGeneration, Ordinal, Outcome,
        QueueMs, ProviderMs, CacheMs, HotloadMs, EndToEndMs, FinalEndToEndMs,
        DraftToFinalMs, HasDraft, HasFinal, AppliedCount, UnboundCount,
        FailedCount, Cancelled, ReanchorCancelled, Error, EventCount, TextPreview)
$publicSlowRows = @($slowSentences | Select-Object SessionId, TraceId, TextId, StartUtc, StartBasis,
        Kind, Priority, Outcome, QueueMs, ProviderMs, CacheMs, HotloadMs,
        EndToEndMs, FinalEndToEndMs, DraftToFinalMs, TextPreview)

$report = [pscustomobject]@{
    ReportSchema = 'translation-timeline-analysis/v1'
    GeneratedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
    InputFiles = @($readResult.Files)
    Parse = $parseSummary
    Sessions = $sessionRows.ToArray()
    StageLatency = $latencySummary
    Upgrade = [pscustomobject]@{
        DraftTraces = @($sentenceRows | Where-Object { $_.HasDraft }).Count
        FinalTraces = @($sentenceRows | Where-Object { $_.HasFinal }).Count
        UpgradedTraces = @($sentenceRows | Where-Object { $_.HasDraft -and $_.HasFinal }).Count
        PendingDrafts = @($sentenceRows | Where-Object { $_.HasDraft -and -not $_.HasFinal }).Count
        Latency = @($latencySummary | Where-Object { $_.Stage -eq 'DraftToFinal' })[0]
    }
    SentenceLatency = $publicSentenceRows
    SlowThresholdMs = $SlowThresholdMs
    SlowSentences = $publicSlowRows
    Notes = @(
        'P50/P95 use the nearest-rank method.',
        'ErrorTraceRatePct = traces with an error / correlated sentence traces.',
        'UnboundRatePct = unbound acknowledgements / applied+unbound+failed acknowledgements.',
        'EndToEndMs uses capture -> applied ACK; request_received is used only when capture is absent.',
        'Cache latency uses provider_item_result -> cache_publish timestamps; cache-hit duration is used directly.',
        'Raw translation and detail fields are never emitted; source previews are redacted and truncated.',
        'Missing stages remain null instead of being guessed.'
    )
}

switch ($OutputFormat) {
    'Object' {
        Write-Output $report
    }
    'Json' {
        Write-Output ($report | ConvertTo-Json -Depth 8)
    }
    default {
        Write-Output 'Translation timeline analysis'
        Write-Output ("Generated (UTC): {0}" -f $report.GeneratedAtUtc)
        Write-Output ("Files: {0}; events: {1}; invalid lines: {2}; schema warnings: {3}; duplicates removed: {4}" -f
            $parseSummary.Files,
            $parseSummary.Events,
            $parseSummary.InvalidLines,
            $parseSummary.SchemaWarnings,
            $parseSummary.DuplicateEvents)

        Format-TableBlock 'Input files' @($report.InputFiles) @('Rotation', 'Lines', 'ValidEvents', 'InvalidLines', 'SchemaWarnings', 'ReadErrors', 'File')
        Format-TableBlock 'Sessions' @($report.Sessions) @('SessionId', 'DurationMs', 'Events', 'Sentences', 'AppliedSentences', 'Drafts', 'Finals', 'Upgrades', 'UpgradePending', 'Reanchors', 'QueueCancelled', 'ReanchorCancelled', 'ErrorEvents', 'ErrorTraceRatePct', 'AppliedAcks', 'UnboundAcks', 'FailedAcks', 'UnboundRatePct')
        Format-TableBlock 'Stage latency (ms)' @($report.StageLatency) @('Stage', 'Count', 'P50Ms', 'P95Ms', 'MaxMs')
        Format-TableBlock 'Per-sentence latency (ms)' @($report.SentenceLatency) @('SessionId', 'TraceId', 'TextId', 'StartUtc', 'StartBasis', 'Priority', 'Outcome', 'QueueMs', 'ProviderMs', 'CacheMs', 'HotloadMs', 'EndToEndMs', 'FinalEndToEndMs', 'DraftToFinalMs')
        Format-TableBlock ("Slow sentences (EndToEndMs >= {0}; top {1})" -f $SlowThresholdMs, $TopSlow) @($report.SlowSentences) @('SessionId', 'TraceId', 'TextId', 'Priority', 'Outcome', 'QueueMs', 'ProviderMs', 'CacheMs', 'HotloadMs', 'EndToEndMs', 'DraftToFinalMs', 'TextPreview')

        Write-Output ''
        Write-Output 'Definitions:'
        foreach ($note in $report.Notes) {
            Write-Output ('  - ' + $note)
        }
    }
}
