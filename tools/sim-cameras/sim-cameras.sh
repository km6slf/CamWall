#!/bin/sh
# Simulated RTSP cameras for trying CamWall without cameras. Needs ffmpeg, and mediamtx on the PATH (or Docker,
# which runs the bluenviron/mediamtx image). Stop with Ctrl+C.
#   sh tools/sim-cameras/sim-cameras.sh
# Cameras, at rtsp://<this computer>:8554/<path> (add them in CamWall with "Add by URL"):
#   pattern          1280x720 15 fps H.264 test pattern with the time, and a 440 Hz AAC tone (for sound recording)
#   hevc             1920x1080 15 fps H.265 test pattern with the time
#   pair, pair_sub   a 1920x1080 main stream and a 640x360 sub stream of one picture (H.264)
#   <clip name>      each .mp4/.mkv file you put in tools/sim-cameras/clips/, looped and copied as it is
# SIM_PORT changes the RTSP port (default 8554; change rtspAddress in mediamtx.yml to match).
set -eu
here=$(cd "$(dirname "$0")" && pwd)
port=${SIM_PORT:-8554}
url="rtsp://127.0.0.1:$port"
command -v ffmpeg >/dev/null || { echo "sim-cameras needs ffmpeg (Debian/Ubuntu: sudo apt install ffmpeg)" >&2; exit 1; }

container=""; pids=""
cleanup() {
  trap - INT TERM EXIT
  for p in $pids; do
    kids=$(pgrep -P "$p" 2>/dev/null || true)
    kill "$p" $kids 2>/dev/null || true
  done
  [ -n "$container" ] && docker rm -f "$container" >/dev/null 2>&1 || true
}
trap cleanup INT TERM EXIT

if command -v mediamtx >/dev/null; then
  mediamtx "$here/mediamtx.yml" &
  pids="$!"
elif command -v docker >/dev/null; then
  container=camwall-sim-cameras
  docker rm -f "$container" >/dev/null 2>&1 || true
  docker run -d --name "$container" --network host -v "$here/mediamtx.yml:/mediamtx.yml:ro" bluenviron/mediamtx:latest >/dev/null
else
  echo "sim-cameras needs mediamtx (https://github.com/bluenviron/mediamtx/releases) on the PATH, or Docker" >&2; exit 1
fi
sleep 2

# The time and the camera's name burned into the picture, when this ffmpeg has drawtext (fontconfig finds a font;
# DejaVu Sans is used when it's installed).
stamp() { # name
  ffmpeg -hide_banner -filters 2>/dev/null | grep -q " drawtext " || { echo null; return; }
  font=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf
  f=""; [ -f "$font" ] && f="fontfile=$font:"
  echo "drawtext=${f}text='$1  %{localtime}':x=20:y=h-th-30:fontsize=36:fontcolor=white:box=1:boxcolor=black@0.6:boxborderw=8"
}

h264="-c:v libx264 -preset veryfast -tune zerolatency -pix_fmt yuv420p -g 30"
# Runs one publisher, and starts it again if it stops (for example while mediamtx restarts).
publish() { # name ffmpeg-arguments...
  name=$1; shift
  ( while :; do
      ffmpeg -hide_banner -loglevel error -nostdin "$@" || true
      echo "sim-cameras: $name stopped; starting it again in 3 s" >&2; sleep 3
    done ) &
  pids="$pids $!"
  echo "  $url/$name" | sed "s/127.0.0.1/<this computer>/"
}

echo "Simulated cameras (add them in CamWall with Add by URL):"
# shellcheck disable=SC2086
publish pattern -re -f lavfi -i testsrc2=size=1280x720:rate=15 -re -f lavfi -i sine=frequency=440:sample_rate=48000 \
  -vf "$(stamp pattern)" $h264 -b:v 1500k -c:a aac -b:a 64k -f rtsp -rtsp_transport tcp "$url/pattern"
publish hevc -re -f lavfi -i testsrc2=size=1920x1080:rate=15 \
  -vf "$(stamp hevc)" -c:v libx265 -preset ultrafast -tune zerolatency -x265-params log-level=error -pix_fmt yuv420p \
  -g 30 -b:v 2000k -f rtsp -rtsp_transport tcp "$url/hevc"
# shellcheck disable=SC2086
publish pair -re -f lavfi -i testsrc=size=1920x1080:rate=15 \
  -filter_complex "[0:v]$(stamp pair),split=2[m][s0];[s0]scale=640:360[s]" \
  -map "[m]" $h264 -b:v 2500k -f rtsp -rtsp_transport tcp "$url/pair" \
  -map "[s]" $h264 -b:v 400k -f rtsp -rtsp_transport tcp "$url/pair_sub"
echo "  $url/pair_sub" | sed "s/127.0.0.1/<this computer>/"
for f in "$here"/clips/*.mp4 "$here"/clips/*.mkv; do
  [ -f "$f" ] || continue
  name=$(basename "$f" | sed 's/\.[^.]*$//; s/[^A-Za-z0-9_-]/_/g')
  publish "$name" -re -stream_loop -1 -i "$f" -c copy -f rtsp -rtsp_transport tcp "$url/$name"
done
echo "Running. Ctrl+C stops the cameras."
wait
