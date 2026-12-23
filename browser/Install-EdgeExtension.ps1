param([string]$RuntimeRoot)
$ErrorActionPreference = 'Stop'
$packageRoot = $PSScriptRoot
$manifest = Get-Content -LiteralPath (Join-Path $packageRoot 'extension\manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $digest = $sha.ComputeHash([Convert]::FromBase64String($manifest.key)) } finally { $sha.Dispose() }
$extensionId = -join ($digest[0..15] | ForEach-Object { [char](97 + ($_ -shr 4)); [char](97 + ($_ -band 15)) })
if (!$RuntimeRoot) {
    $RuntimeRoot = (Get-Content -LiteralPath (Join-Path $packageRoot 'model-location.json') -Raw -Encoding UTF8 | ConvertFrom-Json).runtimeRoot
}
if (![IO.Path]::IsPathRooted($RuntimeRoot)) { $RuntimeRoot = Join-Path $packageRoot $RuntimeRoot }
$RuntimeRoot = (Resolve-Path -LiteralPath $RuntimeRoot).ProviderPath
# OfflineBrowserBackend verifies the selected GGUF or downloads the pinned
# default on first translation. Registration must also work before that.
foreach ($relative in @('python\python.exe', 'llama\llama-server.exe')) {
    if (!(Test-Path -LiteralPath (Join-Path $RuntimeRoot $relative) -PathType Leaf)) { throw "Missing local model component: $relative" }
}
$checksums = Get-Content -LiteralPath (Join-Path $packageRoot 'checksums.json') -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($entry in $checksums) {
    $file = Join-Path $packageRoot $entry.path
    $full = [IO.Path]::GetFullPath($file)
    if (!$full.StartsWith($packageRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid checksum path.' }
    if ((Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash -ne $entry.sha256) { throw "File verification failed: $($entry.path)" }
}
$hostDirectory = Join-Path $packageRoot 'host'
$nativeManifest = Join-Path $hostDirectory 'native-host.json'
$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $hostDirectory 'host-config.json'), (@{ extensionId = $extensionId; runtimeRoot = $RuntimeRoot } | ConvertTo-Json), $utf8)
[IO.File]::WriteAllText($nativeManifest, (@{
    name = 'com.encn_translator.local'; description = 'EN-CN local browser translation'; type = 'stdio'
    path = (Join-Path $hostDirectory 'TranslatorLab.BrowserHost.exe')
    allowed_origins = @("chrome-extension://$extensionId/")
} | ConvertTo-Json), $utf8)
$keyName = 'Software\Microsoft\Edge\NativeMessagingHosts\com.encn_translator.local'
$key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($keyName)
try {
    $previous = $key.GetValue('')
    $backup = Join-Path $hostDirectory 'installation.json'
    if ($previous -ne $nativeManifest -and !(Test-Path -LiteralPath $backup)) {
        [IO.File]::WriteAllText($backup, (@{ previousManifest = $previous } | ConvertTo-Json), $utf8)
    }
    $key.SetValue('', $nativeManifest, [Microsoft.Win32.RegistryValueKind]::String)
} finally { $key.Dispose() }
Write-Host 'Local translation host registered. No model has been started.'
Write-Host "Extension ID: $extensionId"
Write-Host 'Open edge://extensions, enable Developer mode, choose Load unpacked:'
Write-Host (Join-Path $packageRoot 'extension')
