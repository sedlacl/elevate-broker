#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs elevate-broker into %ProgramFiles%\elevate-broker and adds a Start menu shortcut.
.DESCRIPTION
    The broker runs elevated, so its exe must live where only administrators can write.
    Run .\build.ps1 first, then run this script from an elevated PowerShell.
.PARAMETER Uninstall
    Removes the installed files and the shortcut (the audit log goes with them).
#>
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'

$dest = Join-Path $env:ProgramFiles 'elevate-broker'
$shortcut = Join-Path ([Environment]::GetFolderPath('CommonStartMenu')) 'Programs\Elevate Broker.lnk'

if ($Uninstall) {
    Get-Process elevate-broker -ErrorAction SilentlyContinue | Stop-Process -Force
    Remove-Item $shortcut -ErrorAction SilentlyContinue
    Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
    "Removed $dest and the Start menu shortcut."
    return
}

$source = Join-Path $PSScriptRoot 'publish\elevate-broker.exe'
if (-not (Test-Path $source)) { throw "Not built yet: run .\build.ps1 first." }

if (Get-Process elevate-broker -ErrorAction SilentlyContinue) {
    throw 'elevate-broker is running. Close its window (Q) and run the installer again.'
}

New-Item -ItemType Directory -Force $dest | Out-Null
# Only the permissions inherited from Program Files: users can read, admins can write.
icacls $dest /reset /T /Q | Out-Null
Copy-Item $source $dest -Force
New-Item -ItemType Directory -Force (Join-Path $dest 'logs') | Out-Null

$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($shortcut)
$link.TargetPath = Join-Path $dest 'elevate-broker.exe'
$link.Arguments = 'start'
$link.Description = 'Start the elevate-broker approval window'
$link.Save()

"Installed $dest\elevate-broker.exe"
"Start menu: Elevate Broker"
