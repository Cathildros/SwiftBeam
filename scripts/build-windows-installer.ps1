param(
    [string]$AppDir = "",
    [string]$DistDir = "",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($DistDir)) {
    $DistDir = Join-Path $root "dist\win-x64"
}
if ([string]::IsNullOrWhiteSpace($AppDir)) {
    $AppDir = Join-Path $DistDir "app"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $root "Directory.Build.props"
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content $propsPath -Raw
        $Version = $propsXml.Project.PropertyGroup.Version
    }
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = "1.0.0"
}
$Version = $Version.Trim().TrimStart('v', 'V')
$msiVersion = if ($Version -match '^\d+\.\d+\.\d+') { $Matches[0] } else { "1.0.0" }

$guiExe = Join-Path $AppDir "SwiftBeam.exe"
if (-not (Test-Path $guiExe)) {
    throw "SwiftBeam.exe not found in $AppDir. Publish win-x64 app directory first."
}

$wixCmd = Get-Command wix -ErrorAction SilentlyContinue
if (-not $wixCmd) {
    throw "WiX Toolset CLI ('wix') was not found. Install it with: dotnet tool install --global wix --version 5.0.2"
}

$wxsPath = Join-Path $root "installer\windows\SwiftBeam.wxs"
$iconPath = Join-Path $root "src\SwiftBeam.Desktop\Assets\SwiftBeam.ico"
$msiPath = Join-Path $DistDir "SwiftBeam-Setup.msi"

if (Test-Path $msiPath) {
    Remove-Item $msiPath -Force
}

Write-Host "`n=== Building SwiftBeam Windows Installer v$msiVersion (SwiftBeam-Setup.msi) ===" -ForegroundColor Cyan
& wix build "$wxsPath" `
    -ext WixToolset.Util.wixext `
    -arch x64 `
    -b "app=$AppDir" `
    -d "ProductVersion=$msiVersion" `
    -d "IconPath=$iconPath" `
    -o "$msiPath"

if ($LASTEXITCODE -ne 0) {
    throw "Failed to build SwiftBeam-Setup.msi (exit $LASTEXITCODE)"
}

$sizeMb = [math]::Round((Get-Item $msiPath).Length / 1MB, 2)
Write-Host "Built MSI installer: $msiPath ($sizeMb MB)" -ForegroundColor Green
