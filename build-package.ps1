<#
.SYNOPSIS
    Builds, tests, publishes, and packages SpectraDiskManager into an Inno Setup installer (.exe),
    a Portable ZIP archive, and SHA256SUMS.txt ready for GitHub Releases.
.PARAMETER Version
    Override the version string. Defaults to <Version> in Directory.Build.props.
.PARAMETER SelfContained
    Include the .NET 8 Windows Desktop Runtime so target PCs need zero prerequisites (default: $true).
.PARAMETER SkipTests
    Skip running the xUnit test suite before packaging.
#>
param(
    [string]$Version = "",
    [bool]$SelfContained = $true,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
Push-Location $repoRoot

try {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        [xml]$props = Get-Content (Join-Path $repoRoot "Directory.Build.props")
        $Version = $props.Project.PropertyGroup.InformationalVersion.Trim()
        if ([string]::IsNullOrWhiteSpace($Version)) {
            $Version = $props.Project.PropertyGroup.Version.Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = "1.0.0-beta.1"
    }
    $numericVersion = ($Version -split '-')[0]

    Write-Host "==========================================" -ForegroundColor Cyan
    Write-Host " SpectraDiskManager Release Builder v$Version" -ForegroundColor Cyan
    Write-Host " Biohazard Corp / Creator-NL" -ForegroundColor DarkGray
    Write-Host "==========================================" -ForegroundColor Cyan

    # 1. Run automated tests
    if (-not $SkipTests) {
        Write-Host "`n[1/4] Running xUnit test suite..." -ForegroundColor Yellow
        dotnet test "tests\SpectraDiskManager.Tests\SpectraDiskManager.Tests.csproj" -c Release -nologo
        if ($LASTEXITCODE -ne 0) {
            throw "xUnit tests failed (exit $LASTEXITCODE). Packaging aborted."
        }
        Write-Host "All unit tests passed." -ForegroundColor Green
    } else {
        Write-Host "`n[1/4] Skipping unit tests (-SkipTests)." -ForegroundColor DarkYellow
    }

    # 2. Publish win-x64 binaries to publish\app
    Write-Host "`n[2/4] Publishing win-x64 binaries (SelfContained=$SelfContained)..." -ForegroundColor Yellow
    $publishDir = Join-Path $repoRoot "publish\app"
    if (Test-Path $publishDir) {
        Remove-Item $publishDir -Recurse -Force
    }
    $scArg = if ($SelfContained) { "true" } else { "false" }
    dotnet publish "src\SpectraDiskManager.App\SpectraDiskManager.App.csproj" `
        -c Release `
        -r win-x64 `
        --self-contained $scArg `
        -p:PublishSingleFile=false `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $publishDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
    Write-Host "Published binaries to $publishDir" -ForegroundColor Green

    # 3. Compile Inno Setup installer + Portable ZIP
    Write-Host "`n[3/4] Compiling Inno Setup installer & Portable ZIP..." -ForegroundColor Yellow
    $outputDir = Join-Path $repoRoot "installer\output"
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null

    $isccCandidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $isccPath = $null
    foreach ($cand in $isccCandidates) {
        if (Test-Path $cand) {
            $isccPath = $cand
            break
        }
    }
    if (-not $isccPath) {
        $cmd = Get-Command iscc.exe -ErrorAction SilentlyContinue
        if ($cmd) { $isccPath = $cmd.Source }
    }

    $installerExe = Join-Path $outputDir "SpectraDiskManager-v$Version-Setup.exe"
    if (-not $isccPath) {
        Write-Warning "Inno Setup 6 compiler (ISCC.exe) not found. Skipping Setup EXE creation."
    } else {
        Write-Host "Using Inno Setup compiler: $isccPath" -ForegroundColor DarkGray
        $proc = Start-Process -FilePath $isccPath `
            -ArgumentList "/DMyAppVersion=$numericVersion", "/DMyAppReleaseTag=$Version", "installer\SpectraDiskManager.iss" `
            -Wait -NoNewWindow -PassThru
        if ($proc.ExitCode -ne 0) {
            throw "Inno Setup compilation failed with exit code $($proc.ExitCode)."
        }
        Write-Host "Installer created: $installerExe" -ForegroundColor Green
    }

    # Include README / LICENSE inside portable staging copy for the ZIP
    $portableZip = Join-Path $outputDir "SpectraDiskManager-v$Version-Portable.zip"
    if (Test-Path $portableZip) {
        Remove-Item -Force $portableZip
    }
    $portableStage = Join-Path $repoRoot "publish\portable-stage"
    if (Test-Path $portableStage) {
        Remove-Item $portableStage -Recurse -Force
    }
    Copy-Item $publishDir $portableStage -Recurse -Force
    Copy-Item (Join-Path $repoRoot "README.md") (Join-Path $portableStage "README.md") -Force
    Copy-Item (Join-Path $repoRoot "LICENSE") (Join-Path $portableStage "LICENSE") -Force

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($portableStage, $portableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Remove-Item $portableStage -Recurse -Force
    Write-Host "Portable ZIP created: $portableZip" -ForegroundColor Green

    # 4. Generate SHA256SUMS.txt
    Write-Host "`n[4/4] Generating SHA-256 checksums..." -ForegroundColor Yellow
    $hashes = @()
    if (Test-Path $installerExe) {
        $h = Get-FileHash $installerExe -Algorithm SHA256
        $hashes += "$($h.Hash)  $(Split-Path -Leaf $installerExe)"
        Write-Host "Installer SHA-256:    $($h.Hash)" -ForegroundColor Cyan
    }
    if (Test-Path $portableZip) {
        $h = Get-FileHash $portableZip -Algorithm SHA256
        $hashes += "$($h.Hash)  $(Split-Path -Leaf $portableZip)"
        Write-Host "Portable ZIP SHA-256: $($h.Hash)" -ForegroundColor Cyan
    }
    if ($hashes.Count -gt 0) {
        $sumFile = Join-Path $outputDir "SHA256SUMS.txt"
        Set-Content -Path $sumFile -Value ($hashes -join "`r`n") -Encoding ASCII
        Write-Host "Checksums saved to $sumFile" -ForegroundColor Green
    }

    Write-Host "`n==========================================" -ForegroundColor Green
    Write-Host " Release Packaging Complete for v$Version!" -ForegroundColor Green
    Write-Host "==========================================" -ForegroundColor Green
} finally {
    Pop-Location
}
