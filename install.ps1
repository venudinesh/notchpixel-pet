<#
    Install NotchPixel Pet for the current user.

        .\install.ps1                  build if needed, install, launch
        .\install.ps1 -NoLaunch        install without starting it
        .\install.ps1 -NoDesktopShortcut
        .\install.ps1 -NoAutostart

    Per-user, no admin. Everything lands under

        %LOCALAPPDATA%\Programs\NotchPixel.Pet

    with a Start Menu shortcut, an Add/Remove Programs entry and the same
    "Cutti" autostart value the original Tamanotch used, so a machine that had
    Tamanotch installed keeps a single cat, not two.

    Remove it with .\uninstall.ps1, or with Settings > Apps.
#>
[CmdletBinding()]
param(
    [switch]$NoLaunch,
    [switch]$NoDesktopShortcut,
    [switch]$NoAutostart
)

$ErrorActionPreference = 'Stop'

$root    = $PSScriptRoot
$exeName = 'NotchPixel.Pet.exe'

# Works from a source checkout (dist\NotchPixel.Pet) and from the release zip,
# where the app folder sits next to this script.
$dist = Join-Path $root 'dist\NotchPixel.Pet'
if (-not (Test-Path (Join-Path $dist $exeName))) {
    $flat = Join-Path $root 'NotchPixel.Pet'
    if (Test-Path (Join-Path $flat $exeName)) { $dist = $flat }
}

$target  = Join-Path $env:LOCALAPPDATA 'Programs\NotchPixel.Pet'
$exe     = Join-Path $target $exeName
$startMenuDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
$shortcut     = Join-Path $startMenuDir 'NotchPixel Pet.lnk'
$desktopLnk   = Join-Path ([Environment]::GetFolderPath('Desktop')) 'NotchPixel Pet.lnk'
$runKey       = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$uninstKey    = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NotchPixel.Pet'

function Get-AppVersion {
    if (Test-Path $exe) {
        return (Get-Item $exe).VersionInfo.FileVersion
    }
    return $null
}

# ---------------------------------------------------------------- 1. payload

if (-not (Test-Path (Join-Path $dist $exeName))) {
    Write-Host 'dist\NotchPixel.Pet is missing - building it first.'
    & (Join-Path $root 'build.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'build.ps1 failed' }
}

$existing = Get-Process -Name 'NotchPixel.Pet' -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping running NotchPixel.Pet (pid $($existing.Id -join ', '))"
    $existing | Stop-Process -Force
    Start-Sleep -Milliseconds 800
}

# ---------------------------------------------------------------- 2. copy

if (Test-Path $target) { Remove-Item $target -Recurse -Force }
New-Item -ItemType Directory -Path $target -Force | Out-Null
Copy-Item (Join-Path $dist '*') $target -Recurse -Force

if (-not (Test-Path $exe)) { throw "install failed: $exe is missing after copy" }

$version = Get-AppVersion
if (-not $version) { $version = '0.0.0.0' }
Write-Host "Installed $exe  ($version)"

# ---------------------------------------------------------------- 3. shortcuts

$shell = New-Object -ComObject WScript.Shell

New-Item -ItemType Directory -Path $startMenuDir -Force | Out-Null
$sc = $shell.CreateShortcut($shortcut)
$sc.TargetPath       = $exe
$sc.WorkingDirectory = $target
$sc.IconLocation     = "$exe,0"
$sc.Description      = 'NotchPixel Pet - desktop cat'
$sc.Save()
Write-Host "Start Menu shortcut: $shortcut"

if (-not $NoDesktopShortcut) {
    $dc = $shell.CreateShortcut($desktopLnk)
    $dc.TargetPath       = $exe
    $dc.WorkingDirectory = $target
    $dc.IconLocation     = "$exe,0"
    $dc.Description      = 'NotchPixel Pet - desktop cat'
    $dc.Save()
    Write-Host "Desktop shortcut:    $desktopLnk"
}

# ---------------------------------------------------------------- 4. autostart

if (-not $NoAutostart) {
    New-Item -Path $runKey -Force | Out-Null
    Set-ItemProperty -Path $runKey -Name 'NotchPixel Pet' -Value "`"$exe`" --autostart"
    # The original Tamanotch shipped its autostart entry under this name. Drop
    # it on upgrade so the machine does not carry two entries pointing at one exe.
    if ($null -ne (Get-ItemProperty -Path $runKey -Name 'Cutti' -ErrorAction SilentlyContinue)) {
        Remove-ItemProperty -Path $runKey -Name 'Cutti' -ErrorAction SilentlyContinue
    }
    Write-Host 'Autostart: HKCU Run\NotchPixel Pet'
}

# ---------------------------------------------------------------- 5. uninstaller

$uninstallScript = @"
`$ErrorActionPreference = 'Continue'
Get-Process -Name 'NotchPixel.Pet' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
Remove-Item '$shortcut' -Force -ErrorAction SilentlyContinue
Remove-Item '$desktopLnk' -Force -ErrorAction SilentlyContinue
Remove-Item '$uninstKey' -Recurse -Force -ErrorAction SilentlyContinue
`$run = Get-ItemProperty '$runKey' -ErrorAction SilentlyContinue
if (`$run -and `$run.'NotchPixel Pet' -like '*NotchPixel*') {
    Remove-ItemProperty '$runKey' -Name 'NotchPixel Pet' -ErrorAction SilentlyContinue
}
if (`$run -and `$run.Cutti -like '*NotchPixel*') {
    Remove-ItemProperty '$runKey' -Name 'Cutti' -ErrorAction SilentlyContinue
}
Start-Sleep -Milliseconds 300
Remove-Item '$target' -Recurse -Force -ErrorAction SilentlyContinue
"@
Set-Content -Path (Join-Path $target 'uninstall.ps1') -Value $uninstallScript -Encoding UTF8

# ---------------------------------------------------------------- 6. add/remove programs

New-Item -Path $uninstKey -Force | Out-Null
$uninstProps = @{
    DisplayName     = 'NotchPixel Pet'
    DisplayVersion  = ($version -replace '\.0$', '')
    Publisher       = 'venudinesh'
    DisplayIcon     = "$exe,0"
    InstallLocation = $target
    UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$target\uninstall.ps1`""
    QuietUninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$target\uninstall.ps1`""
    NoModify        = 1
    NoRepair        = 1
    EstimatedSize   = [int](((Get-ChildItem $target -Recurse -File | Measure-Object Length -Sum).Sum) / 1KB)
}
foreach ($k in $uninstProps.Keys) { Set-ItemProperty -Path $uninstKey -Name $k -Value $uninstProps[$k] }
Write-Host 'Registered in Settings > Apps as "NotchPixel Pet"'

# ---------------------------------------------------------------- 7. launch

if (-not $NoLaunch) {
    Start-Process -FilePath $exe -WorkingDirectory $target | Out-Null
    Write-Host 'Launched.'
}

Write-Host ''
Write-Host "Done. $target"
