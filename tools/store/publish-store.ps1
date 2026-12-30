# Builds the self-contained single-project MSIX for the Microsoft Store submission.
# The package uses the Partner Center identity in src\HantekDso.App\Package.appxmanifest and is
# intentionally left unsigned; Partner Center signs Store packages during certification.
#
# Usage (from repository root):
#   pwsh -File tools/store/publish-store.ps1
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutputRoot = (Join-Path $PSScriptRoot '..\..\artifacts\store'),
    [string]$RepositoryRoot = (Join-Path $PSScriptRoot '..\..')
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path $RepositoryRoot).Path
$out = [System.IO.Path]::GetFullPath($OutputRoot)
$publishDir = Join-Path $out 'publish'
$msixDir = Join-Path $out 'msix'

Remove-Item $msixDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $publishDir -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $msixDir, $publishDir | Out-Null

$project = Join-Path $repo 'src\HantekDso.App\HantekDso.App.csproj'
& dotnet publish $project `
    -c $Configuration `
    -r $Runtime `
    -p:Platform=x64 `
    -p:StorePackage=true `
    "-p:AppxPackageDir=$msixDir\" `
    -o $publishDir `
    --nologo `
    -v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$msix = Get-ChildItem $msixDir -Recurse -Filter *.msix | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msix) {
    throw "No .msix was produced under $msixDir"
}

Write-Host ""
Write-Host "MSIX package: $($msix.FullName)"
Write-Host "Size: $([math]::Round($msix.Length / 1MB, 1)) MB"
Write-Host "Upload this unsigned .msix to the Partner Center submission Packages page."
