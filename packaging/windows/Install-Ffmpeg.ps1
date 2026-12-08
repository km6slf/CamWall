# CamWall installers (CamWall, CamWall NVR, CamWall AI): make ffmpeg usable by the services. Needs administrator rights.
#   -Winget   install ffmpeg first (winget, Gyan.FFmpeg, machine-wide)
#   -Remove   delete the shared copy (the last CamWall product's uninstaller)
# Why: winget, run from an elevated installer, unpacks ffmpeg with the installing user's permissions only (that user,
# Administrators, SYSTEM), so the service accounts (NT SERVICE\CamWall, CamWallNvr, CamWallAi) can't run it, from
# the package folder or through its link in WinGet\Links. So this
#   1. gives Users read and run access to winget's ffmpeg package folder (as Program Files normally has), and
#   2. copies ffmpeg.exe and ffprobe.exe (and any DLLs next to them) to "C:\Program Files\CamWall ffmpeg", where they
#      take Program Files' permissions. All three programs look there before the PATH (CamWall.Core FfmpegLocator),
#      and a later winget upgrade can't take it away from them. Run again by each installer, it refreshes the copy.
# A log goes to %TEMP%\camwall-ffmpeg-setup.log.
param([switch]$Winget, [switch]$Remove)
$ErrorActionPreference = 'Continue'
$dest = Join-Path $env:ProgramFiles 'CamWall ffmpeg'
$logFile = Join-Path $env:TEMP 'camwall-ffmpeg-setup.log'
function Write-Log([string]$m) { $l = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss ') + $m; Write-Host $l; try { Add-Content -Path $logFile -Value $l } catch { } }

if ($Remove) {
  if (Test-Path $dest) { Remove-Item -Recurse -Force $dest -ErrorAction SilentlyContinue; Write-Log "removed $dest" }
  exit 0
}

if ($Winget) {
  $wg = Get-Command winget.exe -ErrorAction SilentlyContinue
  if (-not $wg) { Write-Log 'winget not found: ffmpeg not installed (install it from https://www.gyan.dev/ffmpeg/builds/ or with winget later)' }
  else {
    Write-Log 'winget install Gyan.FFmpeg (machine-wide)'
    $out = & $wg.Source install --id Gyan.FFmpeg -e --scope machine --silent --accept-source-agreements --accept-package-agreements 2>&1
    foreach ($l in @($out)) { $t = "$l".Trim(); if ($t -match '[A-Za-z]{3}') { Write-Log "  $t" } }
  }
}

# winget's machine-wide ffmpeg: the newest ffmpeg.exe under Program Files\WinGet\Packages\*FFmpeg*
$src = $null
$pk = Join-Path $env:ProgramFiles 'WinGet\Packages'
if (Test-Path $pk) {
  $src = Get-ChildItem $pk -Directory -Filter '*FFmpeg*' -ErrorAction SilentlyContinue |
    ForEach-Object { Get-ChildItem $_.FullName -Recurse -Filter 'ffmpeg.exe' -ErrorAction SilentlyContinue } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
}
if (-not $src) {
  # or what its link points to
  $link = Get-Item (Join-Path $env:ProgramFiles 'WinGet\Links\ffmpeg.exe') -ErrorAction SilentlyContinue
  if ($link -and $link.Target) { $t = @($link.Target)[0]; if (Test-Path $t) { $src = Get-Item $t } }
}
if (-not $src) {
  if (Test-Path (Join-Path $dest 'ffmpeg.exe')) { Write-Log "no winget ffmpeg; keeping $dest" } else { Write-Log 'no winget ffmpeg found: nothing to do' }
  exit 0
}
$bin = $src.DirectoryName
Write-Log "winget ffmpeg: $($src.FullName)"

# 1. the package folder: Users may read and run (the top folder of the package, inherited by everything in it)
$pkgDir = $bin
while ($pkgDir -and (Split-Path -Parent $pkgDir) -ne $pk) { $pkgDir = Split-Path -Parent $pkgDir }
if ($pkgDir) {
  & "$env:SystemRoot\System32\icacls.exe" $pkgDir /grant '*S-1-5-32-545:(OI)(CI)RX' /T /C /Q 2>&1 | Out-Null
  Write-Log "granted Users read and run on $pkgDir"
}

# 2. the shared copy. A file in use (a service running it) is moved aside first; leftovers go next time.
New-Item -ItemType Directory -Force $dest | Out-Null
Get-ChildItem $dest -Filter '*.old*' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
$files = @(Get-ChildItem $bin -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -in @('ffmpeg.exe', 'ffprobe.exe') -or $_.Extension -eq '.dll' })
$copied = 0
foreach ($f in $files) {
  $to = Join-Path $dest $f.Name
  $old = Get-Item $to -ErrorAction SilentlyContinue
  if ($old -and $old.Length -eq $f.Length -and $old.LastWriteTimeUtc -eq $f.LastWriteTimeUtc) { continue }
  try { Copy-Item $f.FullName $to -Force -ErrorAction Stop }
  catch {
    try { Rename-Item $to ($f.Name + '.old' + (Get-Random)) -ErrorAction Stop; Copy-Item $f.FullName $to -Force -ErrorAction Stop }
    catch { Write-Log "could not copy $($f.Name): $($_.Exception.Message)"; continue }
  }
  $copied++
}
# the copies take the folder's permissions (Program Files: Users read and run, only administrators change them)
& "$env:SystemRoot\System32\icacls.exe" $dest /reset /T /C /Q 2>&1 | Out-Null
Write-Log "$dest`: $copied file(s) updated, $($files.Count) in all"
exit 0
