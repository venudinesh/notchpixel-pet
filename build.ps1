<#
    Build a portable folder you can zip and hand to someone.

        .\build.ps1              Release, framework-dependent
        .\build.ps1 -SelfContained   bundles the .NET runtime (~150 MB)

    Output: dist\NotchPixel.Pet\
#>
[CmdletBinding()]
param(
    [switch]$SelfContained,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist\NotchPixel.Pet'

if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

$args = @(
    'publish'
    (Join-Path $root 'NotchPixel.Pet.csproj')
    '-c', $Configuration
    '-r', 'win-x64'
    '-o', $dist
    '-v', 'quiet'
    '--nologo'
)

if ($SelfContained) {
    $args += @('--self-contained', 'true')
    $args += @('-p:PublishSingleFile=false')
} else {
    $args += @('--self-contained', 'false')
}

& dotnet @args
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Trim build-only artifacts that do not belong in a hand-off folder.
Get-ChildItem $dist -Filter *.xml -File | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem $dist -Filter *.pdb -File | Remove-Item -Force -ErrorAction SilentlyContinue

$exe = Join-Path $dist 'NotchPixel.Pet.exe'
$www = Join-Path $dist 'wwwroot'
if (-not (Test-Path $exe)) { throw "publish produced no exe at $exe" }
if (-not (Test-Path $www)) { throw "publish produced no wwwroot at $www" }

$size = [math]::Round(((Get-ChildItem $dist -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host ""
Write-Host "  $dist"
Write-Host "  $size MB, $((Get-ChildItem $www -Recurse -File).Count) wwwroot files"
Write-Host ""
Write-Host "  Run: $exe"
