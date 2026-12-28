#Requires -Version 5.1
<#
.SYNOPSIS
  Installs Setplecs for the current user, without administrator privileges.

.DESCRIPTION
  Copies the application to %LOCALAPPDATA%\Programs\Setplecs, creates the Start menu shortcut
  (and optionally one on the desktop) and registers the uninstaller in the user's "Installed apps" (HKCU).
  It does not modify existing data: the inventory lives in %LOCALAPPDATA%\Setplecs and is kept between versions.

.PARAMETER Source
  Folder with Setplecs.exe. By default, the "Setplecs" subfolder next to this script.

.PARAMETER Desktop
  Also creates a desktop shortcut.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\Install-Setplecs.ps1
#>
[CmdletBinding()]
param(
    [string]$Source,
    [switch]$Desktop
)
$ErrorActionPreference = 'Stop'

# Script folder. In Windows PowerShell 5.1, $PSScriptRoot may be empty in the default values of the parameters.
$here = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $Source) { $Source = Join-Path $here 'Setplecs' }

function Write-Line($text, $color = 'Gray') { Write-Host $text -ForegroundColor $color }

if (-not [Environment]::Is64BitOperatingSystem) { throw 'Setplecs requires 64-bit Windows (x64).' }
$build = [Environment]::OSVersion.Version.Build
if ($build -lt 19041) { throw "Windows 10 2004 (19041) or later is required; Windows 11 is recommended. Detected version: $build." }

$exe = Join-Path $Source 'Setplecs.exe'
if (-not (Test-Path $exe)) { throw "$exe not found. Run the script from the extracted package folder." }

$target = Join-Path $env:LOCALAPPDATA 'Programs\Setplecs'
$version = (Get-Item $exe).VersionInfo.ProductVersion

# Is Setplecs running?
$running = Get-Process -Name 'Setplecs' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($target, 'OrdinalIgnoreCase') }
if ($running) { throw 'Setplecs is open. Close it (its sessions will be disconnected) and run the installer again.' }

Write-Line "Installing Setplecs $version in $target" 'Cyan'

# Copy to a temporary folder, then swap: an interrupted installation does not leave a mix of versions.
$tmp = "$target.new"
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
New-Item -ItemType Directory -Path $tmp -Force | Out-Null
Copy-Item -Path (Join-Path $Source '*') -Destination $tmp -Recurse -Force
Copy-Item -Path (Join-Path $here 'Uninstall-Setplecs.ps1') -Destination $tmp -Force
# Remove the "downloaded from the Internet" mark from the copied files (Mark of the Web).
Get-ChildItem $tmp -Recurse -File | Unblock-File

if (Test-Path $target) {
    $old = "$target.old"
    if (Test-Path $old) { Remove-Item $old -Recurse -Force }
    Rename-Item $target $old
    Rename-Item $tmp $target
    Remove-Item $old -Recurse -Force -ErrorAction SilentlyContinue
} else {
    New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
    Rename-Item $tmp $target
}

# Shortcuts
$shell = New-Object -ComObject WScript.Shell
$programs = [Environment]::GetFolderPath('Programs')
$lnk = $shell.CreateShortcut((Join-Path $programs 'Setplecs.lnk'))
$lnk.TargetPath = Join-Path $target 'Setplecs.exe'
$lnk.WorkingDirectory = $target
$lnk.Description = 'Setplecs - infrastructure access'
$lnk.IconLocation = (Join-Path $target 'Setplecs.exe') + ',0'
$lnk.Save()
if ($Desktop) {
    $d = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Desktop')) 'Setplecs.lnk'))
    $d.TargetPath = $lnk.TargetPath; $d.WorkingDirectory = $target; $d.IconLocation = $lnk.IconLocation; $d.Save()
}

# Per-user uninstall entry
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Setplecs'
New-Item -Path $key -Force | Out-Null
$uninstall = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$target\Uninstall-Setplecs.ps1`""
$size = [int]((Get-ChildItem $target -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
Set-ItemProperty $key -Name DisplayName -Value 'Setplecs'
Set-ItemProperty $key -Name DisplayVersion -Value $version
Set-ItemProperty $key -Name Publisher -Value 'Setplecs'
Set-ItemProperty $key -Name InstallLocation -Value $target
Set-ItemProperty $key -Name DisplayIcon -Value (Join-Path $target 'Setplecs.exe')
Set-ItemProperty $key -Name UninstallString -Value $uninstall
Set-ItemProperty $key -Name QuietUninstallString -Value "$uninstall -Silent"
Set-ItemProperty $key -Name EstimatedSize -Value $size -Type DWord
Set-ItemProperty $key -Name NoModify -Value 1 -Type DWord
Set-ItemProperty $key -Name NoRepair -Value 1 -Type DWord

# Requirement: WebView2 Runtime (included in Windows 11) for the SSH terminal.
$wv = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
$hasWebView2 = @("HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}", "HKLM:\$wv", "HKCU:\$wv") |
    Where-Object { (Test-Path $_) -and ((Get-ItemProperty $_ -ErrorAction SilentlyContinue).pv -notin @($null, '', '0.0.0.0')) }
# Requirement: Remote Desktop control (mstscax.dll), present in Windows.
$hasRdp = Test-Path (Join-Path $env:SystemRoot 'System32\mstscax.dll')

Write-Line ''
Write-Line 'Setplecs installed.' 'Green'
Write-Line " Program:    $target"
Write-Line "  Data:      $env:LOCALAPPDATA\Setplecs (kept when updating or uninstalling)"
Write-Line '  Start:     Start menu > Setplecs'
if (-not $hasWebView2) { Write-Line '  WARNING: WebView2 Runtime not detected. The SSH terminal needs it: https://go.microsoft.com/fwlink/p/?LinkId=2124703' 'Yellow' }
if (-not $hasRdp) { Write-Line '  WARNING: mstscax.dll not found; RDP sessions will not be available.' 'Yellow' }
