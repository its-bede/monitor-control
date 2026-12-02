<#
.SYNOPSIS
  Builds the shareable release: self-contained MonitorControl.exe, the packed
  Stream Deck plugin and the guide, zipped to release\MonitorControl-<version>-win-x64.zip.

.PARAMETER NuGetSource
  NuGet feed used to restore the .NET runtime packs (needed for self-contained builds).
#>
param(
    [string]$NuGetSource = 'https://api.nuget.org/v3/index.json'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\MonitorControl'
$plugin = Join-Path $root 'streamdeck-plugin'

$version = (Select-Xml -Path (Join-Path $project 'MonitorControl.csproj') -XPath '//Version').Node.InnerText
$out = Join-Path $root 'release'
$stage = Join-Path $out "MonitorControl-$version"
$zip = Join-Path $out "MonitorControl-$version-win-x64.zip"

Write-Host "== Monitor Control $version" -ForegroundColor Cyan
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

Write-Host '== Publishing self-contained exe' -ForegroundColor Cyan
dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $stage --source $NuGetSource -nologo -v q
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

Write-Host '== Building and packing Stream Deck plugin' -ForegroundColor Cyan
Push-Location $plugin
try {
    npm run build --silent
    if ($LASTEXITCODE) { throw 'plugin build failed' }
    npx streamdeck pack dev.monitorcontrol.ddc.sdPlugin --output $stage --force
    if ($LASTEXITCODE) { throw 'plugin pack failed' }
}
finally {
    Pop-Location
}
Move-Item (Join-Path $stage 'dev.monitorcontrol.ddc.streamDeckPlugin') (Join-Path $stage 'Monitor Control.streamDeckPlugin') -Force

Copy-Item (Join-Path $root 'docs\ANLEITUNG.txt') $stage

Write-Host '== Creating zip' -ForegroundColor Cyan
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip

Get-ChildItem $stage | Format-Table Name, @{ n = 'MB'; e = { '{0:N1}' -f ($_.Length / 1MB) } } -AutoSize
Write-Host ("== Done: {0} ({1:N1} MB)" -f $zip, ((Get-Item $zip).Length / 1MB)) -ForegroundColor Green
