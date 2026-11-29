#Requires -Version 5.1
<#
.SYNOPSIS
    Installs MegaMusic for the current user.
    Run from the folder containing MegaMusic.exe.
#>

$ErrorActionPreference = "Stop"

$src     = $PSScriptRoot
$exe     = Join-Path $src "MegaMusic.exe"
$lic     = Join-Path $src "LICENSE"
$dest    = "$env:LOCALAPPDATA\Programs\MegaMusic"
$lnkPath = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\MegaMusic.lnk"

if (-not (Test-Path $exe)) {
    Write-Error "MegaMusic.exe not found in $src. Run install.ps1 from the same folder as MegaMusic.exe."
    exit 1
}

Write-Host "Installing MegaMusic to $dest ..."
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $exe $dest -Force
if (Test-Path $lic) { Copy-Item $lic $dest -Force }

Write-Host "Creating Start Menu shortcut ..."
$shell    = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($lnkPath)
$shortcut.TargetPath       = "$dest\MegaMusic.exe"
$shortcut.WorkingDirectory = $dest
$shortcut.IconLocation     = "$dest\MegaMusic.exe,0"
$shortcut.Description      = "MegaMusic"
$shortcut.Save()

Write-Host ""
Write-Host "Done. MegaMusic is installed." -ForegroundColor Green
Write-Host "Find it in the Start Menu or run: $dest\MegaMusic.exe"
