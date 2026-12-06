<#
    Remove NotchPixel Pet for the current user.

        .\uninstall.ps1                remove the app, shortcuts and autostart
        .\uninstall.ps1 -KeepData      leave %LOCALAPPDATA%\NotchPixel behind

    The pet's own state (coins, pet life, album) lives in

        %LOCALAPPDATA%\NotchPixel\Pet

    which is a separate path from the install directory, so reinstalling keeps
    it. Pass -KeepData to keep it on the way out too.
#>
[CmdletBinding()]
param(
    [switch]$KeepData
)

$ErrorActionPreference = 'Continue'

$target     = Join-Path $env:LOCALAPPDATA 'Programs\NotchPixel.Pet'
$shortcut   = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\NotchPixel Pet.lnk'
$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'NotchPixel Pet.lnk'
$runKey     = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$uninstKey  = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NotchPixel.Pet'
$data       = Join-Path $env:LOCALAPPDATA 'NotchPixel'

Get-Process -Name 'NotchPixel.Pet' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 900

Remove-Item $shortcut   -Force -ErrorAction SilentlyContinue
Remove-Item $desktopLnk -Force -ErrorAction SilentlyContinue
Remove-Item $uninstKey  -Recurse -Force -ErrorAction SilentlyContinue

$run = Get-ItemProperty $runKey -ErrorAction SilentlyContinue
if ($run -and $run.'NotchPixel Pet' -like '*NotchPixel*') {
    Remove-ItemProperty $runKey -Name 'NotchPixel Pet' -ErrorAction SilentlyContinue
    Write-Host 'Autostart entry removed.'
}
if ($run -and $run.Cutti -like '*NotchPixel*') {
    Remove-ItemProperty $runKey -Name 'Cutti' -ErrorAction SilentlyContinue
    Write-Host 'Legacy autostart entry removed.'
}

Start-Sleep -Milliseconds 300
Remove-Item $target -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Removed $target"

if (-not $KeepData) {
    Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Removed $data"
} else {
    Write-Host "Kept $data"
}

Write-Host 'NotchPixel Pet uninstalled.'
