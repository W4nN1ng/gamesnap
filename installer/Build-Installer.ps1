param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '1.0.0',
    [string]$DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$dotnetPath = (Get-Command $DotNet -CommandType Application).Source
$root = Split-Path -Parent $PSScriptRoot
$publishFolder = Join-Path $root 'obj\installer\win-x64'
$outputFolder = Join-Path $root '发布\安装包'
$msi = Join-Path $outputFolder "GameSnap-$Version-win-x64.msi"

& $dotnetPath publish (Join-Path $root 'GameSnap.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None `
    "-p:Version=$Version" -o $publishFolder
if ($LASTEXITCODE -ne 0) { throw "GameSnap publish failed ($LASTEXITCODE)." }

New-Item -ItemType Directory -Force -Path $outputFolder | Out-Null
Push-Location $PSScriptRoot
try {
    & $dotnetPath tool restore
    if ($LASTEXITCODE -ne 0) { throw "WiX tool restore failed ($LASTEXITCODE)." }

    & $dotnetPath tool run wix build GameSnap.wxs -arch x64 -o $msi `
        -d "Version=$Version" `
        -d "AppExe=$(Join-Path $publishFolder 'GameSnap.exe')" `
        -d "AppIcon=$(Join-Path $root 'GameSnap.ico')" `
        -intermediateFolder (Join-Path $root 'obj\installer\wix')
    if ($LASTEXITCODE -ne 0) { throw "Installer build failed ($LASTEXITCODE)." }
} finally {
    Pop-Location
}

Get-Item -LiteralPath $msi
