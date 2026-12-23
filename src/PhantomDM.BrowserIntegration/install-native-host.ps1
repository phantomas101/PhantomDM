<#
.SYNOPSIS
  Registers (or unregisters) the PhantomDM Native Messaging host for
  Chrome, Edge, and Firefox under HKCU (current user only, no admin).

.EXAMPLE
  .\install-native-host.ps1 -ExtensionId abcdefghijklmnopqrstuvwxyz012345
  .\install-native-host.ps1 -ExtensionId phantomdm@example.com -FirefoxOnly
  .\install-native-host.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [string]$ExtensionId,
    [string]$HostPath = (Join-Path $PSScriptRoot 'PhantomDM.NativeHost.exe'),
    [switch]$ChromeOnly,
    [switch]$EdgeOnly,
    [switch]$FirefoxOnly,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$HostName = 'com.phantomdm.nativehost'
$InstallDir = Join-Path $env:LOCALAPPDATA 'PhantomDM\nativehost'

$Browsers = @(
    @{ Name = 'Chrome';  Template = 'com.phantomdm.nativehost.chrome.json';
       Registry = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$HostName";  Only = $ChromeOnly },
    @{ Name = 'Edge';    Template = 'com.phantomdm.nativehost.edge.json';
       Registry = "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$HostName"; Only = $EdgeOnly },
    @{ Name = 'Firefox'; Template = 'com.phantomdm.nativehost.firefox.json';
       Registry = "HKCU:\Software\Mozilla\NativeMessagingHosts\$HostName";        Only = $FirefoxOnly }
)
$AnyOnly = $ChromeOnly -or $EdgeOnly -or $FirefoxOnly

foreach ($browser in $Browsers) {
    if ($AnyOnly -and -not $browser.Only) { continue }

    if ($Uninstall) {
        if (Test-Path $browser.Registry) {
            Remove-Item $browser.Registry -Recurse -Force
            Write-Host "Unregistered PhantomDM host for $($browser.Name)."
        }
        continue
    }

    if (-not $ExtensionId) {
        throw "Pass -ExtensionId (Chrome/Edge extension id, or Firefox add-on id) so the browser allows the extension to talk to the host."
    }
    if (-not (Test-Path $HostPath)) {
        throw "Native host executable not found: $HostPath (pass -HostPath)."
    }

    $templatePath = Join-Path $PSScriptRoot "manifests\$($browser.Template)"
    if (-not (Test-Path $templatePath)) {
        throw "Manifest template not found: $templatePath"
    }

    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    $manifestPath = Join-Path $InstallDir $browser.Template
    $json = (Get-Content $templatePath -Raw).
        Replace('__HOST_PATH__', $HostPath.Replace('\', '\\')).
        Replace('__EXTENSION_ID__', $ExtensionId)
    Set-Content -Path $manifestPath -Value $json -Encoding UTF8

    New-Item -Path $browser.Registry -Force | Out-Null
    Set-ItemProperty -Path $browser.Registry -Name '(Default)' -Value $manifestPath
    Write-Host "Registered PhantomDM host for $($browser.Name): $manifestPath"
}

if ($Uninstall) {
    Write-Host 'Done. Restart the browser(s) to drop the host connection.'
} else {
    Write-Host 'Done. Restart the browser(s), then the PhantomDM extension can reach the host.'
}
