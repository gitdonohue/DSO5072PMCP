#Requires -Version 5.1
<#
.SYNOPSIS
    Binds Microsoft's inbox WinUSB driver to a Hantek DSO5000-series scope (USB\VID_049F&PID_505A).

.DESCRIPTION
    Builds and signs a small device-specific WinUSB INF package, trusts its locally generated
    code-signing certificate on this PC, and installs the package with pnputil.

    This is the command-line alternative to binding WinUSB with Zadig. It changes the driver
    bound to the scope's rear USB-B port; close Hantek Scope, this workbench, and other scope
    clients first. Run from an elevated PowerShell window.

    To undo:
      1. pnputil /enum-drivers                     (find the oemNN.inf whose Original Name is HantekDsoWinUsb.inf)
      2. pnputil /delete-driver oemNN.inf /uninstall
      3. Remove the certificate "CN=HantekDSO Local WinUSB Package" from
         LocalMachine\My, LocalMachine\Root and LocalMachine\TrustedPublisher if you no longer
         want to trust it, then rescan devices / reinstall another driver.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This script must be run from an elevated (Run as administrator) PowerShell window.'
}

$sourceDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$work = Join-Path $env:TEMP 'HantekDsoWinUsbPackage'
$infName = 'HantekDsoWinUsb.inf'
$cdfName = 'HantekDsoWinUsb.cdf'
$catName = 'HantekDsoWinUsb.cat'

New-Item -ItemType Directory -Force -Path $work | Out-Null
Copy-Item (Join-Path $sourceDir $infName) (Join-Path $work $infName) -Force
Copy-Item (Join-Path $sourceDir $cdfName) (Join-Path $work $cdfName) -Force
Remove-Item (Join-Path $work $catName) -ErrorAction SilentlyContinue

# Locate makecat.exe and signtool.exe from the newest installed Windows 10/11 SDK.
$kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$kitDir = Get-ChildItem -Path $kitsRoot -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^10\.' } |
    Sort-Object Name -Descending |
    Where-Object { (Test-Path (Join-Path $_.FullName 'x64\makecat.exe')) -and (Test-Path (Join-Path $_.FullName 'x64\signtool.exe')) } |
    Select-Object -First 1
if (-not $kitDir) {
    throw "Could not find makecat.exe and signtool.exe under $kitsRoot. Install the Windows SDK signing tools."
}

$makecat = Join-Path $kitDir.FullName 'x64\makecat.exe'
$signtool = Join-Path $kitDir.FullName 'x64\signtool.exe'
$inf = Join-Path $work $infName
$cat = Join-Path $work $catName

Write-Host "Using Windows SDK tools from $($kitDir.FullName)\x64"
Write-Host 'Building catalog...'
Push-Location $work
try {
    & $makecat -v $cdfName
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $cat)) {
        throw "makecat failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

$subject = 'CN=HantekDSO Local WinUSB Package'
Write-Host 'Preparing local code-signing certificate...'
$cert = Get-ChildItem Cert:\LocalMachine\My |
    Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(1) } |
    Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject $subject `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -NotAfter (Get-Date).AddYears(5)
}
Write-Host "Certificate thumbprint: $($cert.Thumbprint)"

$cerPath = Join-Path $work 'HantekDsoWinUsb.cer'
Export-Certificate -Cert $cert -FilePath $cerPath -Type CERT -Force | Out-Null
& certutil.exe -addstore -f Root $cerPath | Out-Null
if ($LASTEXITCODE -ne 0) { throw "certutil failed to add the certificate to LocalMachine\\Root (exit $LASTEXITCODE)." }
& certutil.exe -addstore -f TrustedPublisher $cerPath | Out-Null
if ($LASTEXITCODE -ne 0) { throw "certutil failed to add the certificate to LocalMachine\\TrustedPublisher (exit $LASTEXITCODE)." }

Write-Host 'Signing catalog...'
& $signtool sign /fd SHA256 /sm /s My /sha1 $cert.Thumbprint $cat
if ($LASTEXITCODE -ne 0) {
    throw "signtool failed with exit code $LASTEXITCODE."
}

Write-Host 'Installing WinUSB package...'
& pnputil.exe /add-driver $inf /install
if ($LASTEXITCODE -ne 0) {
    throw "pnputil failed with exit code $LASTEXITCODE. If the scope is still bound to another driver, remove that package or update the driver in Device Manager and retry."
}

Start-Sleep -Seconds 3
& pnputil.exe /scan-devices | Out-Null
Start-Sleep -Seconds 2

Write-Host ''
Write-Host 'Device state:'
Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object { $_.InstanceId -match 'VID_049F&PID_505A' } |
    Format-List Status, Class, FriendlyName, InstanceId, Problem

Write-Host 'Expected result: Status OK, Class USBDevice, service WINUSB.'
Write-Host 'Run "dotnet run --project src\HantekDso.Cli -- probe --device auto" from the repository root to test the scope.'
