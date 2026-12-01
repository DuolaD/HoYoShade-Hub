param(
    [string] $Architecture = "x64",
    [string] $Version = "1.0.0",
    [string] $Output = "build/HoYoShadeHub",
    [switch] $Dev
)

$ErrorActionPreference = "Stop";

if ($Dev) {
    dotnet publish src/HoYoShadeHub -c Release -r "win-$Architecture" -o "$Output/app-$Version" -p:Platform=$Architecture -p:DefineConstants=DEV -p:PublishReadyToRun=true -p:PublishTrimmed=false -p:Version=$Version;
}
else {
    dotnet publish src/HoYoShadeHub -c Release -r "win-$Architecture" -o "$Output/app-$Version" -p:Platform=$Architecture -p:PublishReadyToRun=true -p:PublishTrimmed=false -p:Version=$Version;
}
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish src/HoYoShadeHub failed with exit code $LASTEXITCODE."
}

$env:Path += ';C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\';
$env:Path += ';C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\';

$launcherOutDir = (Resolve-Path $Output).ProviderPath.TrimEnd('\', '/') + '\';
msbuild src/HoYoShadeHub.Launcher "-property:Configuration=Release;Platform=$Architecture;OutDir=$launcherOutDir";
if ($LASTEXITCODE -ne 0) {
    throw "msbuild src/HoYoShadeHub.Launcher failed with exit code $LASTEXITCODE."
}

Add-Content "$Output/version.ini" -Value "exe_path=app-$Version\HoYoShadeHub.exe";

Remove-Item "$Output/HoYoShadeHub.pdb" -Force;