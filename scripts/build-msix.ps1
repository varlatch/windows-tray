<#
.SYNOPSIS
SPIKE: packs a published Varlatch for Windows folder as an MSIX.

.DESCRIPTION
Takes what scripts/build.ps1 publishes for one runtime (the self-contained
app), adds packaging/AppxManifest.xml and its images, and packs it with
makeappx from the Microsoft.Windows.SDK.BuildTools package the app already
restores. For the Store the package goes to Partner Center unsigned (the
Store signs it); -Pfx signs it for a local test.

.EXAMPLE
scripts/build-msix.ps1 -AppDir dist\publish\win-x64 -Version 0.4.0 -Arch x64 `
  -Publisher 'CN=Varlatch MSIX Spike Test' -Pfx test.pfx -PfxPassword (Read-Host -AsSecureString)
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$AppDir,
    [Parameter(Mandatory)] [string]$Version,
    [ValidateSet('x64', 'arm64')] [string]$Arch = 'x64',
    # From Partner Center > Product identity for a Store build.
    [string]$IdentityName = 'Robotsson.Varlatch',
    [Parameter(Mandatory)] [string]$Publisher,
    [string]$PublisherDisplayName = 'Robotsson',
    [string]$Out = 'dist',
    # makeappx.exe and signtool.exe; by default from the NuGet cache.
    [string]$SdkBin,
    [string]$Pfx,
    [securestring]$PfxPassword
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if (-not $SdkBin) {
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $tool = Get-ChildItem (Join-Path $nuget 'microsoft.windows.sdk.buildtools') -Recurse -Filter makeappx.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq 'x64' } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $tool) { throw 'makeappx.exe not found: restore the app first, or pass -SdkBin.' }
    $SdkBin = $tool.DirectoryName
}

# MSIX versions have four parts, and the Store wants the last one 0.
$core = ($Version -replace '[-+].*$', '')
$msixVersion = (@($core.Split('.')) + @('0', '0', '0'))[0..2] -join '.'
$msixVersion += '.0'

$stage = Join-Path ([IO.Path]::GetTempPath()) ("varlatch-msix-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    Copy-Item (Join-Path $AppDir '*') $stage -Recurse
    # The direct download's uninstaller has no place in a package.
    Remove-Item (Join-Path $stage 'uninstall.ps1') -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $root 'packaging\Images') $stage -Recurse
    # A packaged app's resource index is resources.pri.
    if ((Test-Path (Join-Path $stage 'Varlatch.pri')) -and -not (Test-Path (Join-Path $stage 'resources.pri'))) {
        Copy-Item (Join-Path $stage 'Varlatch.pri') (Join-Path $stage 'resources.pri')
    }
    $manifest = Get-Content -Raw (Join-Path $root 'packaging\AppxManifest.xml')
    $manifest = $manifest.Replace('$IDENTITY_NAME$', $IdentityName).Replace('$PUBLISHER$', [Security.SecurityElement]::Escape($Publisher)).
        Replace('$PUBLISHER_DISPLAY_NAME$', [Security.SecurityElement]::Escape($PublisherDisplayName)).
        Replace('$VERSION$', $msixVersion).Replace('$ARCH$', $Arch)
    [IO.File]::WriteAllText((Join-Path $stage 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding $false))

    New-Item -ItemType Directory -Force -Path $Out | Out-Null
    $msix = Join-Path (Resolve-Path $Out) "Varlatch-for-Windows-$Version-$Arch.msix"
    & (Join-Path $SdkBin 'makeappx.exe') pack /o /h SHA256 /d $stage /p $msix
    if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)" }

    if ($Pfx) {
        $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($PfxPassword))
        & (Join-Path $SdkBin 'signtool.exe') sign /fd SHA256 /f $Pfx /p $plain $msix
        if ($LASTEXITCODE -ne 0) { throw "signtool failed ($LASTEXITCODE)" }
    }
    Write-Host $msix
} finally {
    Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
}
