#Requires -Version 5.1
<#
.SYNOPSIS
  Uninstalls Setplecs for the current user.

.DESCRIPTION
  Removes the program, the shortcuts and the uninstall entry.
  By default it KEEPS the inventory (%LOCALAPPDATA%\Setplecs) and the credentials in Credential Manager,
  so that you can reinstall without losing data.

.PARAMETER RemoveData
  Also deletes %LOCALAPPDATA%\Setplecs (inventory, backups, logs and terminal cache). Make a backup first
  from Settings > Create backup if you need it.

.PARAMETER RemoveCredentials
  Deletes the generic credentials "Setplecs/cred/*" from Windows Credential Manager.

.PARAMETER Silent
  Does not ask for confirmation.
#>
[CmdletBinding()]
param([switch]$RemoveData, [switch]$RemoveCredentials, [switch]$Silent)
$ErrorActionPreference = 'Stop'

$target = Join-Path $env:LOCALAPPDATA 'Programs\Setplecs'
if (-not $Silent) {
    $extra = @()
    if ($RemoveData) { $extra += 'the inventory and local backups' }
    if ($RemoveCredentials) { $extra += 'the saved Setplecs credentials' }
    $msg = "Setplecs will be uninstalled from $target" + $(if ($extra) { ' and it will delete ' + ($extra -join ' and ') } else { '. The inventory and the credentials are kept' }) + '. Continue? (y/N)'
    if ((Read-Host $msg) -notmatch '^(y|yes)$') { Write-Host 'Canceled.'; exit 1 }
}

if (Get-Process -Name 'Setplecs' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($target, 'OrdinalIgnoreCase') }) {
    throw 'Setplecs is open. Close it before uninstalling.'
}

Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'Setplecs.lnk') -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Setplecs.lnk') -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Setplecs' -Recurse -ErrorAction SilentlyContinue

if ($RemoveCredentials) {
    # cmdkey lists "Target: LegacyGeneric:target=Setplecs/cred/..." (the prefix depends on the Windows language).
    $targets = cmdkey /list | Select-String -Pattern 'target=(Setplecs/cred/[0-9a-f]{32})' | ForEach-Object { $_.Matches[0].Groups[1].Value } | Sort-Object -Unique
    foreach ($t in $targets) { cmdkey /delete:$t | Out-Null }
    Write-Host "Setplecs credentials deleted: $($targets.Count)"
}
if ($RemoveData) {
    Remove-Item (Join-Path $env:LOCALAPPDATA 'Setplecs') -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host 'Local data deleted.'
}

# The script itself lives inside the folder: it is deleted after exiting.
$cmd = "Start-Sleep -Seconds 2; Remove-Item -LiteralPath '$target' -Recurse -Force -ErrorAction SilentlyContinue"
Start-Process powershell.exe -ArgumentList '-NoProfile', '-WindowStyle', 'Hidden', '-Command', $cmd -WindowStyle Hidden
Write-Host 'Setplecs uninstalled.'
