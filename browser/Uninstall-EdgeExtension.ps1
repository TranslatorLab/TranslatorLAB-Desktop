$ErrorActionPreference = 'Stop'
$keyName = 'Software\Microsoft\Edge\NativeMessagingHosts\com.encn_translator.local'
$nativeManifest = Join-Path $PSScriptRoot 'host\native-host.json'
$key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($keyName, $true)
if ($key) {
    try {
        if ($key.GetValue('') -eq $nativeManifest) {
            $backup = Join-Path $PSScriptRoot 'host\installation.json'
            $previous = if (Test-Path -LiteralPath $backup) { (Get-Content -LiteralPath $backup -Raw -Encoding UTF8 | ConvertFrom-Json).previousManifest }
            if ($previous -and (Test-Path -LiteralPath $previous -PathType Leaf)) { $key.SetValue('', $previous) }
            else { $key.DeleteValue('', $false) }
            Write-Host 'This package native host registration has been removed.'
        } else { Write-Host 'Another package owns the native host registration; it was preserved.' }
    } finally { $key.Dispose() }
}
Write-Host 'Remove the extension from edge://extensions to stop its browser processes.'
Write-Host 'Shared models and the game translator have been preserved.'
