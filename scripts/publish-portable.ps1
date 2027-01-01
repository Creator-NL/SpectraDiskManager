<#
.SYNOPSIS
    Publishes a portable Windows x64 build of SpectraDiskManager ready to copy to another PC.
.PARAMETER SelfContained
    Include the .NET 8 Desktop Runtime so the target test computer does not need .NET 8 installed.
    Default is $true for hassle-free testing on any Windows 10/11 machine.
.PARAMETER OutputDir
    Target folder for the portable bundle. Defaults to .\publish\SpectraDiskManager-win-x64.
#>
param(
    [bool]$SelfContained = $true,
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "publish\SpectraDiskManager-win-x64"
}

$appProj = Join-Path $repoRoot "src\SpectraDiskManager.App\SpectraDiskManager.App.csproj"
Write-Host "Publishing SpectraDiskManager (win-x64, SelfContained=$SelfContained) -> $OutputDir" -ForegroundColor Cyan

if (Test-Path $OutputDir) {
    Remove-Item $OutputDir -Recurse -Force
}

$scArg = if ($SelfContained) { "true" } else { "false" }
dotnet publish $appProj `
    -c Release `
    -r win-x64 `
    --self-contained $scArg `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $OutputDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Include docs & README in the portable folder for quick reference on the bench PC.
Copy-Item (Join-Path $repoRoot "README.md") (Join-Path $OutputDir "README.md") -Force
if (Test-Path (Join-Path $repoRoot "docs\IMPLEMENTATION_PLAN.md")) {
    Copy-Item (Join-Path $repoRoot "docs\IMPLEMENTATION_PLAN.md") (Join-Path $OutputDir "IMPLEMENTATION_PLAN.md") -Force
}

Write-Host ""
Write-Host "Portable build ready:" -ForegroundColor Green
Write-Host "  $OutputDir\SpectraDiskManager.exe" -ForegroundColor Yellow
Write-Host "Copy this folder to a USB drive and run SpectraDiskManager.exe as Administrator on your test PC." -ForegroundColor Gray
