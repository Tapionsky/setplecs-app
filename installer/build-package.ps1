#Requires -Version 5.1
<#
.SYNOPSIS
  Generates the Setplecs package for Windows x64 from Windows (equivalent of build-package.sh).

.DESCRIPTION
  Publishes the self-contained application (it includes .NET; no separate installation), puts together the package folder
  with the installation scripts, compresses it to artifacts\Setplecs-<version>-win-x64.zip and writes SHA256SUMS.txt.
  If WiX 5 is available ("wix" command), it also generates the MSI with the wizard from installer\msi\wix5.
  It installs nothing and does not touch user data.

.PARAMETER Source
  NuGet package source for the restore (nuget.org by default), in case the NuGet configuration has none.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\installer\build-package.ps1
#>
[CmdletBinding()]
param([string]$Source = 'https://api.nuget.org/v3/index.json')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw '<Version> not found in Directory.Build.props.' }
$out = Join-Path $root 'artifacts'
$publish = Join-Path $out 'publish\Setplecs'
$name = "Setplecs-$version-win-x64"
$pkg = Join-Path $out "package\$name"
$zip = Join-Path $out "$name.zip"

Write-Host "Setplecs $version · publishing (Release, win-x64, self-contained)" -ForegroundColor Cyan
foreach ($d in (Join-Path $out 'publish'), (Join-Path $out 'package')) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
& dotnet publish src/Setplecs.App -c Release -r win-x64 --self-contained true -o $publish -nologo --source $Source
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

New-Item -ItemType Directory -Path (Join-Path $pkg 'Setplecs') -Force | Out-Null
Get-ChildItem $publish -Recurse -File | Where-Object { $_.Extension -notin '.pdb', '.xml' } | ForEach-Object {
    $rel = $_.FullName.Substring($publish.Length).TrimStart('\')
    $dest = Join-Path (Join-Path $pkg 'Setplecs') $rel
    New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
    Copy-Item $_.FullName $dest
}
foreach ($f in 'Install-Setplecs.ps1', 'Uninstall-Setplecs.ps1', 'Install.cmd', 'README.txt') { Copy-Item (Join-Path $PSScriptRoot $f) $pkg }

$exe = Join-Path $pkg 'Setplecs\Setplecs.exe'
$ver = (Get-Item $exe).VersionInfo
Write-Host "Setplecs.exe · product version $($ver.ProductVersion) · file $($ver.FileVersion)"

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $pkg -DestinationPath $zip -CompressionLevel Optimal

$msi = $null
$wix = Get-Command wix -ErrorAction SilentlyContinue
if (-not $wix -and (Test-Path "$env:USERPROFILE\.dotnet\tools\wix.exe")) { $wix = Get-Command "$env:USERPROFILE\.dotnet\tools\wix.exe" }
if ($wix) {
    # MSI with the wizard (WiX 5 + WixToolset.UI.wixext 5.0.2). It only carries the package binaries: no user data.
    $w = Join-Path $PSScriptRoot 'msi\wix5'
    $msi = Join-Path $out "$name.msi"
    if (Test-Path $msi) { Remove-Item $msi -Force }
    Write-Host "Generating $name.msi with WiX $(& $wix.Source --version)" -ForegroundColor Cyan
    & $wix.Source build -arch x64 -ext WixToolset.UI.wixext -culture en-US -loc (Join-Path $w 'Setplecs.en-US.wxl') `
        -d "Version=$version" -d "SourceDir=$(Join-Path $pkg 'Setplecs')" `
        -d "IconFile=$(Join-Path $root 'src\Setplecs.App\Assets\brand\setplecs.ico')" -d "UiDir=$(Join-Path $PSScriptRoot 'msi\ui')" `
        -d "WizardDll=$(Join-Path $PSScriptRoot 'wizard\wizard.dll')" `
        (Join-Path $w 'Setplecs.wxs') (Join-Path $w 'SetplecsUI.wxs') -o $msi
    if ($LASTEXITCODE -ne 0) { throw 'Building the MSI failed.' }
    Remove-Item ([IO.Path]::ChangeExtension($msi, '.wixpdb')) -ErrorAction SilentlyContinue
} else {
    Write-Host 'WARNING: WiX is not installed; the MSI is not generated. To generate it: dotnet tool install --global wix --version 5.0.2 and wix extension add -g WixToolset.UI.wixext/5.0.2' -ForegroundColor Yellow
}

$sums = Get-ChildItem $out -File | Where-Object { $_.Extension -in '.zip', '.msi' } | ForEach-Object {
    "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
}
$sums | Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Get-ChildItem $out -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
Get-Content (Join-Path $out 'SHA256SUMS.txt')
