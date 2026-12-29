# Builds everything a release needs, into dist:
#   FrameLift.exe                       one self-contained file
#   FrameLift-Setup-<version>.exe       the installer (skipped with -ExeOnly)
param([switch]$ExeOnly)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    $version = ([xml](Get-Content src/FrameLift/FrameLift.csproj -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    Remove-Item dist -Recurse -Force -ErrorAction SilentlyContinue
    dotnet publish src/FrameLift -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
    Get-ChildItem dist -File | Where-Object { $_.Name -notin @("FrameLift.exe") } | Remove-Item -Force
    "Published: " + (Resolve-Path dist\FrameLift.exe)
    if ($ExeOnly) { return }

    dotnet restore installer/tools.csproj
    if ($LASTEXITCODE -ne 0) { throw "Could not fetch Inno Setup" }
    $packages = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
    $iscc = Get-ChildItem (Join-Path $packages "tools.innosetup") -Recurse -Filter ISCC.exe | Select-Object -First 1
    if (-not $iscc) { throw "ISCC.exe was not in the Inno Setup package" }
    & $iscc.FullName /Qp "/DAppVersion=$version" installer\FrameLift.iss
    if ($LASTEXITCODE -ne 0) { throw "Building the installer failed" }
    "Installer: " + (Resolve-Path "dist\FrameLift-Setup-$version.exe")
}
finally { Pop-Location }
