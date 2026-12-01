param(
    [string] $Architecture = "",
    [string] $Version = "1.0.0",
    [string] $Output = "build/HoYoShadeHub",
    [int] $DiffCount = 5,
    [array] $DiffTags = @()
)

$ErrorActionPreference = "Stop";

function ConvertTo-TargetArchitecture {
    param(
        [string] $Name
    )

    switch ($Name.ToString().Trim().ToUpperInvariant()) {
        "AMD64" { return "x64" }
        "X64"   { return "x64" }
        "ARM64" { return "arm64" }
        default {
            throw "Unsupported architecture '$Name'. Supported architectures are: x64, arm64."
        }
    }
}

function Get-HostArchitecture {
    $rawArch = $null

    # On PowerShell 7+ (.NET Core), OSArchitecture reports the native OS architecture even under emulation.
    if ($PSVersionTable.PSEdition -eq "Core") {
        $rawArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    }

    # On Windows PowerShell 5.1, read the non-redirected system registry value so x64/x86 emulation on ARM64 is not misreported.
    if ([string]::IsNullOrWhiteSpace($rawArch)) {
        try {
            $regEnv = Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment" -Name "PROCESSOR_ARCHITECTURE" -ErrorAction Stop
            $rawArch = $regEnv.PROCESSOR_ARCHITECTURE
        }
        catch {
        }
    }

    if ([string]::IsNullOrWhiteSpace($rawArch)) {
        try {
            $rawArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        }
        catch {
        }
    }

    if ([string]::IsNullOrWhiteSpace($rawArch)) {
        $rawArch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    }

    return ConvertTo-TargetArchitecture -Name $rawArch
}

$archSource = "specified"
if ([string]::IsNullOrWhiteSpace($Architecture)) {
    $Architecture = Get-HostArchitecture
    $archSource = "auto-detected"
}
else {
    $Architecture = ConvertTo-TargetArchitecture -Name $Architecture
}

Write-Host "========================================" -ForegroundColor Cyan;
Write-Host "  Fast Build Mode (Test)" -ForegroundColor Cyan;
Write-Host "  - Target Architecture: $Architecture ($archSource)" -ForegroundColor Cyan;
Write-Host "  - Setup Installer Build: ENABLED (Fast Compression)" -ForegroundColor Green;
Write-Host "  - HDiff creation: DISABLED" -ForegroundColor Yellow;
Write-Host "========================================" -ForegroundColor Cyan;
Write-Host "";

$cleanupTargets = @(
    $Output
)
foreach ($target in $cleanupTargets) {
    Remove-Item -Recurse -Force $target -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Path $Output -Force | Out-Null
New-Item -ItemType Directory -Force -Path "src/HoYoShadeHub.Setup/Assets" | Out-Null
Remove-Item "src/HoYoShadeHub.Setup/Assets/HoYoShadeHub.7z" -Force -ErrorAction SilentlyContinue

# 1. Run the build script to compile launcher and main app
.\build.ps1 -Version $Version -Architecture $Architecture -Output $Output;

# 2. Build the hollow Setup program (uninstaller)
Write-Host "Building hollow Setup program for uninstallation..." -ForegroundColor Green
dotnet publish src/HoYoShadeHub.Setup -c Release -r "win-$Architecture" -o "build/setup_temp/" -p:Version=$Version
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish src/HoYoShadeHub.Setup (hollow) failed with exit code $LASTEXITCODE."
}
$hollowSetupExe = "build/HoYoShadeHub.Setup.exe"
Move-Item "build/setup_temp/HoYoShadeHub.Setup.exe" $hollowSetupExe -Force
Remove-Item "build/setup_temp" -Recurse -Force -ErrorAction SilentlyContinue

# 3. Copy hollow Setup program to the app version folder
Copy-Item $hollowSetupExe "$Output/app-$Version/HoYoShadeHub.Setup.exe" -Force

# 4. Compress the app version folder into Assets/HoYoShadeHub.7z (for embedding in the Setup installer)
if (!(Get-Module -Name 7Zip4Powershell -ListAvailable)) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12;
    if (!(Get-PackageProvider -Name NuGet -ListAvailable -ErrorAction SilentlyContinue)) {
        Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force | Out-Null;
    }
    Install-Module -Name 7Zip4Powershell -Scope CurrentUser -Force;
}
Write-Host "Compressing app files into HoYoShadeHub.7z (Fast Mode)..." -ForegroundColor Green
$setupAssetsDir = (Resolve-Path "src/HoYoShadeHub.Setup/Assets").ProviderPath
$setupArchivePath = Join-Path $setupAssetsDir "HoYoShadeHub.7z"
$appVersionDir = (Resolve-Path "$Output/app-$Version").ProviderPath
Remove-Item $setupArchivePath -ErrorAction SilentlyContinue
# Compress the contents of the app version folder with Fast level for testing speed
Compress-7Zip -ArchiveFileName "HoYoShadeHub.7z" -Path $appVersionDir -OutputPath $setupAssetsDir -CompressionLevel Fast
if (!(Test-Path $setupArchivePath)) {
    throw "Failed to create $setupArchivePath."
}

# 5. Build the final Setup program with the embedded HoYoShadeHub.7z
Write-Host "Building final Setup installer..." -ForegroundColor Green
dotnet publish src/HoYoShadeHub.Setup -c Release -r "win-$Architecture" -o "build/setup_final/" -p:Version=$Version
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish src/HoYoShadeHub.Setup (final) failed with exit code $LASTEXITCODE."
}
$setupInstaller = "HoYoShadeHub_Setup_$($Version)_$($Architecture).exe"
$setupInstallerPath = "build/$setupInstaller"
Move-Item "build/setup_final/HoYoShadeHub.Setup.exe" $setupInstallerPath -Force
Remove-Item "build/setup_final" -Recurse -Force -ErrorAction SilentlyContinue

# Clean up temporary Assets/HoYoShadeHub.7z and hollow uninstaller
Remove-Item "src/HoYoShadeHub.Setup/Assets/HoYoShadeHub.7z" -Force -ErrorAction SilentlyContinue
Remove-Item $hollowSetupExe -Force -ErrorAction SilentlyContinue
Remove-Item "$Output/app-$Version/HoYoShadeHub.Setup.exe" -Force -ErrorAction SilentlyContinue

# Build completed
Write-Host "";
Write-Host "========================================" -ForegroundColor Green;
Write-Host "  Build Completed Successfully!" -ForegroundColor Green;
Write-Host "========================================" -ForegroundColor Green;
Write-Host "Portable folder output: $Output" -ForegroundColor Cyan;
Write-Host "Setup installer output: $setupInstallerPath" -ForegroundColor Cyan;
Write-Host "";
