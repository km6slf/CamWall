# Simulated RTSP cameras for trying CamWall without cameras (Windows). Needs ffmpeg and mediamtx
# (https://github.com/bluenviron/mediamtx/releases), on the PATH or in this folder. Stop with Ctrl+C.
#   powershell -ExecutionPolicy Bypass -File tools\sim-cameras\sim-cameras.ps1
# Cameras, at rtsp://<this computer>:8554/<path> (add them in CamWall with "Add by URL"):
#   pattern          1280x720 15 fps H.264 test pattern with the time, and a 440 Hz AAC tone (for sound recording)
#   hevc             1920x1080 15 fps H.265 test pattern with the time
#   pair, pair_sub   a 1920x1080 main stream and a 640x360 sub stream of one picture (H.264)
#   <clip name>      each .mp4/.mkv file you put in tools\sim-cameras\clips\, looped and copied as it is
# The time stamp uses font.ttf in this folder (copied from Arial the first time), so ffmpeg never sees a C:\ path.
# The first run may bring up a Windows Firewall prompt for mediamtx: allow Private networks only, or Cancel if the
# cameras are only for CamWall on this computer.
param([int]$Port = 8554)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot

function Find-Tool($name) {
  $local = Join-Path $here "$name.exe"
  if (Test-Path $local) { return $local }
  $c = Get-Command $name -ErrorAction SilentlyContinue
  if ($c) { return $c.Source }
  return $null
}
$ffmpeg = Find-Tool "ffmpeg"
$mediamtx = Find-Tool "mediamtx"
if (-not $ffmpeg) { throw "sim-cameras needs ffmpeg (winget install Gyan.FFmpeg), on the PATH or in $here" }
if (-not $mediamtx) { throw "sim-cameras needs mediamtx.exe (https://github.com/bluenviron/mediamtx/releases), on the PATH or in $here" }

# drawtext with a font file next to this script, named without a drive letter (ffmpeg's filter syntax trips on "C:")
$font = Join-Path $here "font.ttf"
if (-not (Test-Path $font)) {
  $arial = Join-Path $env:WINDIR "Fonts\arial.ttf"
  if (Test-Path $arial) { Copy-Item $arial $font }
}
function Get-Stamp($name) {
  if (-not (Test-Path $font)) { return "null" }
  return "drawtext=fontfile=font.ttf:text='$name  %{localtime}':x=20:y=h-th-30:fontsize=36:fontcolor=white:box=1:boxcolor=black@0.6:boxborderw=8"
}

$url = "rtsp://127.0.0.1:$Port"
$h264 = "-c:v libx264 -preset veryfast -tune zerolatency -pix_fmt yuv420p -g 30"
$cams = [ordered]@{
  "pattern" = "-re -f lavfi -i testsrc2=size=1280x720:rate=15 -re -f lavfi -i sine=frequency=440:sample_rate=48000 " +
              "-vf `"$(Get-Stamp 'pattern')`" $h264 -b:v 1500k -c:a aac -b:a 64k -f rtsp -rtsp_transport tcp $url/pattern"
  "hevc"    = "-re -f lavfi -i testsrc2=size=1920x1080:rate=15 -vf `"$(Get-Stamp 'hevc')`" " +
              "-c:v libx265 -preset ultrafast -tune zerolatency -x265-params log-level=error -pix_fmt yuv420p -g 30 -b:v 2000k " +
              "-f rtsp -rtsp_transport tcp $url/hevc"
  "pair"    = "-re -f lavfi -i testsrc=size=1920x1080:rate=15 " +
              "-filter_complex `"[0:v]$(Get-Stamp 'pair'),split=2[m][s0];[s0]scale=640:360[s]`" " +
              "-map `"[m]`" $h264 -b:v 2500k -f rtsp -rtsp_transport tcp $url/pair " +
              "-map `"[s]`" $h264 -b:v 400k -f rtsp -rtsp_transport tcp $url/pair_sub"
}
$clips = Join-Path $here "clips"
if (Test-Path $clips) {
  foreach ($f in Get-ChildItem $clips -File | Where-Object { $_.Extension -in ".mp4", ".mkv" }) {
    $name = ($f.BaseName -replace '[^A-Za-z0-9_-]', '_')
    $cams[$name] = "-re -stream_loop -1 -i `"$($f.FullName)`" -c copy -f rtsp -rtsp_transport tcp $url/$name"
  }
}

$procs = @{}
function Start-Publisher($name) {
  $script:procs[$name] = Start-Process -FilePath $ffmpeg -ArgumentList ("-hide_banner -loglevel error -nostdin " + $cams[$name]) `
    -WorkingDirectory $here -NoNewWindow -PassThru
}

$server = Start-Process -FilePath $mediamtx -ArgumentList "`"$(Join-Path $here 'mediamtx.yml')`"" -WorkingDirectory $here -NoNewWindow -PassThru
try {
  Start-Sleep -Seconds 2
  if ($server.HasExited) { throw "mediamtx stopped at once: is port $Port already in use?" }
  Write-Host "Simulated cameras (add them in CamWall with Add by URL):"
  foreach ($name in $cams.Keys) {
    Start-Publisher $name
    Write-Host "  rtsp://<this computer>:$Port/$name"
    if ($name -eq "pair") { Write-Host "  rtsp://<this computer>:$Port/pair_sub" }
  }
  Write-Host "Running. Ctrl+C stops the cameras."
  while ($true) {
    Start-Sleep -Seconds 3
    if ($server.HasExited) { throw "mediamtx stopped" }
    foreach ($name in @($procs.Keys)) {
      if ($procs[$name].HasExited) { Write-Warning "$name stopped; starting it again"; Start-Publisher $name }
    }
  }
}
finally {
  foreach ($p in $procs.Values) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
  if (-not $server.HasExited) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
}
