#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Linux packaging helper: a self-contained publish per architecture, packed as a .tar.xz.

.DESCRIPTION
  Produces artifacts/release/DotUninstall-linux-<arch>-<version>.tar.xz for linux-x64 and linux-arm64.
  The archive holds one top-level folder, DotUninstall/, with the executable DotNetUninstall next to its
  libraries. It is a folder publish, not a single file, because the Skia desktop head loads native
  libraries (SkiaSharp, HarfBuzz) that a single-file bundle would have to extract at every start.

  Cross-publishing works from macOS and Windows too; only the .tar.xz step needs `tar` with xz support
  (bsdtar on macOS and GNU tar on Linux both have it).

.EXAMPLE
  ./scripts/package-linux.ps1
  ./scripts/package-linux.ps1 -Rids linux-x64
#>
param(
  [string[]]$Rids = @('linux-x64', 'linux-arm64'),
  [string]$Configuration = 'Release',
  [string]$Framework = 'net10.0-desktop'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Step($m){ Write-Host "[STEP] $m" -ForegroundColor Cyan }
function Info($m){ Write-Host "[INFO] $m" -ForegroundColor DarkGray }

$Project = Join-Path $PSScriptRoot '../DotNetUninstall/DotNetUninstall.csproj'
if (-not (Test-Path $Project)) { throw "Project file not found: $Project" }

# Same convention as the other packaging scripts: the version is the latest v* tag (the tag itself in CI).
$tag = ''
try { $tag = git describe --tags --abbrev=0 2>$null } catch { }
if ($tag) { $tag = $tag.Trim(); if ($tag -match '^v') { $tag = $tag.Substring(1) } }
if (-not $tag) { $tag = '0.1.0' }
$Version = $tag
Step "Version resolved: $Version"

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$ReleaseOut = Join-Path $RepoRoot 'artifacts/release'
$Stage = Join-Path $RepoRoot 'artifacts/linux'
New-Item -ItemType Directory -Force -Path $ReleaseOut | Out-Null
Remove-Item $Stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $Stage | Out-Null

foreach ($rid in $Rids) {
  if ($rid -notin @('linux-x64', 'linux-arm64')) { throw "Unsupported runtime identifier: $rid" }
  $arch = $rid.Substring('linux-'.Length)

  Step "Publishing $rid"
  $publishDir = Join-Path $Stage "$rid/DotUninstall"
  dotnet restore $Project -r $rid --nologo | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed for $rid (exit $LASTEXITCODE)." }
  dotnet publish $Project -c $Configuration -f $Framework -r $rid --self-contained true -p:DebugType=portable -o $publishDir --nologo | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid (exit $LASTEXITCODE)." }

  $exe = Join-Path $publishDir 'DotNetUninstall'
  if (-not (Test-Path $exe)) { throw "The executable was not produced for ${rid}: $exe" }

  $archive = Join-Path $ReleaseOut "DotUninstall-linux-$arch-$Version.tar.xz"
  Remove-Item $archive -Force -ErrorAction SilentlyContinue
  Step "Packing $archive"
  # -C keeps the archive rooted at DotUninstall/. xz is the compressor on both bsdtar and GNU tar.
  # COPYFILE_DISABLE stops bsdtar on macOS from adding AppleDouble (._*) entries.
  $env:COPYFILE_DISABLE = '1'
  tar -cJf $archive -C (Join-Path $Stage $rid) DotUninstall
  if ($LASTEXITCODE -ne 0) { throw "tar failed for $rid (exit $LASTEXITCODE)." }
  Info ("{0}: {1:N1} MB" -f (Split-Path $archive -Leaf), ((Get-Item $archive).Length / 1MB))
}

Step 'Done'
