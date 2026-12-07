# CamWall AI

CamWall AI is the analysis add-on for CamWall 2.2. It watches cameras, detects and tracks people, and raises
events from a per-camera profile. The events appear as badges on CamWall's wall and on the NVR's timeline. It also
draws live overlays (boxes, zones, alerts) over CamWall's tiles.

You manage cameras and users in CamWall. The AI gets the camera list and a copy of the accounts from CamWall. See
[Add-ons](addons.md) for pairing, permissions and what CamWall shares.

## Install

| System | Package | Runs as |
|---|---|---|
| Windows 10/11 x64 | `CamWallAI-<v>-windows-x64-setup.exe` | service `CamWallAi`, virtual account `NT SERVICE\CamWallAi` |
| Debian/Ubuntu (amd64, arm64) | `camwall-ai_<v>_<arch>.deb` | systemd unit `camwall-ai`, user `camwall-ai` |
| Other Linux | `camwall-ai-<v>-linux-<arch>.tar.gz`, then `sudo ./install.sh` | the same |
| macOS | `camwall-ai-<v>-macos-<arch>.tar.gz`, then `sudo ./install.sh` | launchd daemon, hidden user `_camwallai` |
| Docker | `packaging/docker/docker-compose.ai.yml` | container `camwall-ai`, host networking |

After installing, open `http://localhost:8090/` on the AI computer. It shows a pairing code. In CamWall, open
**Settings > Add-ons**, find CamWall AI (or type its address) and enter the code. New cameras are analysed with
the *Event space* profile. Change the profile, frame rate and zones per camera on the AI's pages.

Data lives in `%ProgramData%\CamWallAI` (Windows), `/var/lib/camwall-ai` (Linux) or
`/Library/Application Support/CamWallAI` (macOS).

## Requirements

- **ffmpeg 6 or later** decodes the video. The AI uses hardware decoding (CUDA, Quick Sync, D3D11VA/DXVA2, VA-API, VideoToolbox)
  when a short test at startup passes. The Windows installer can install ffmpeg with winget. On Linux, install
  the `ffmpeg` package. The Docker image's ffmpeg is the distribution's (5.1 on Debian bookworm), which works but
  is older than this recommends.
- **A detector.** The AI picks the first one that works (`"backend"` in `config.json` or `--backend`):
  1. **MemryX MX3** (M.2 module). This needs the MemryX runtime (on Linux: `memx-drivers`, `memx-accl`,
     `mxa-manager`; on Windows: the MemryX SDK driver) and the compiled model `models/memryx/yolox_s.dfp` (see
     `src/CamWall.Ai/models/README.md`). Detection then takes almost no CPU.
  2. **ONNX Runtime** with YOLOX-S (`models/yolox_s.onnx`). It uses a GPU provider when the installed runtime has
     one (CUDA, DirectML, OpenVINO or CoreML), else the CPU. `--backend onnx-cpu` forces the CPU.

  On the CPU, plan on about 100 ms per frame on a recent 8-core laptop. That is about two cameras at 5 fps.
  The AI's Status page shows the measured rate and how many cameras fit at 5 fps. When the detector falls behind,
  quiet cameras drop to 1 fps first, then every camera drops to 2 fps.

The packages include the models. When building from source, run `src/CamWall.Ai/tools/get-models` first (see
[Building from source](building.md)).

## Face watch

Users with the *face search* permission can start a live **face watch** from CamWall: one enrolled face per watch,
checked on the cameras an admin marks as face watch cameras, with possible matches shown only to them. Its limits,
the legal notes and the setup are in [Face watch](face-watch.md). It needs the face models (YuNet and SFace,
`tools/get-models`) and decodes those cameras' main streams while a watch is active.

## Where the AI gets its video

For each camera, the AI uses the first source that works:

1. the NVR's relay of the camera's own stream (no extra connection to the camera)
2. CamWall's relay (CamWall's existing camera connection)
3. the camera directly (RTSP)

If a source stops delivering for 10 seconds, the AI moves to the next one. When a better source comes back, it
switches back at a quiet moment, with no event open, or after 10 minutes at the latest. The AI's Status page shows
each camera's source.

## Box history

So the NVR can draw boxes over recorded video ([AI overlays on playback](nvr.md#ai-overlays-on-playback)), the AI
keeps what it tracked: per camera, at most 5 analysed frames a second, and only frames with something tracked in
them. Each box is its normalised corners (3 decimals), label, track number, confidence and, for a track in an
alert, the alert's severity and name. Frames are collected in memory into chunks of up to 10 seconds and written
to the `box_history` table in `ai.db` (one row per camera per chunk, Brotli-compressed JSON) by a background
thread, away from the detector.

Size depends on the scene: a crowded street with about 20 people in view takes about 700 bytes a second (60 MB a
day); a quiet camera takes almost nothing. Chunks older than `boxHistoryDays` (default 7; 0 keeps none) are
deleted at startup and every hour. The NVR's own retention isn't mirrored: kept event and deployment footage can
outlast the boxes, and then plays without them.

Paired peers read it with the signed `GET /api/svc/boxes?camera=&from=&to=` (UTC ms on the AI's clock, at most
2 minutes): `{ok, intervalMs, frames:[{utc, boxes:[[x1, y1, x2, y2, label, track, score(, severity, alert)]]}]}`.

## Network and ports

| Direction | Port | What for |
|---|---|---|
| Inbound | TCP 8090 | web pages, service calls from CamWall and the NVR, live detections (`--port`, or `"port"` in `config.json`) |
| Inbound/outbound | UDP 5353 multicast (this network segment only) | mDNS: announces `_camwall-ai._tcp` so CamWall's **Find add-ons on this network** sees it. `"mdns": false` turns it off |
| Outbound | CamWall (8088) and the NVR (8089) | relays, events, signed service calls |
| Outbound | the cameras' RTSP (usually TCP 554) | only when no relay is available |

The Windows installer adds two firewall rules for `CamWallAI.exe`: TCP 8090 from private address ranges, and UDP
5353 from the local subnet. Both apply on private and domain networks only. Uninstalling removes them.

## Permissions

- The service runs under its own account (above), never as an administrator or root. Its data folder (the account
  copy, pairing secrets, `ai.db`) is readable only by that account, SYSTEM/root and administrators.
- On Linux the account is added to the `video` and `render` groups, and to the group that owns `/dev/memx*`.
- Signing in: from a CamWall link (signed, 5 minutes, works once), or directly with a CamWall user name and
  password checked against the account copy. Any CamWall user can view the AI's pages. *manage analysis* is
  needed to change profiles and zones. Admins have every permission. Before pairing, and until CamWall has sent its
  accounts, requests from the AI computer itself are let in as an admin so it can be set up.

## What crosses an RF link

- Events (a few hundred bytes each) to CamWall and the NVR.
- Live detections for CamWall's overlays, only while someone watches a camera with overlays on. Mesh viewers get
  at most 2 updates a second.
- Box history for the NVR's playback overlays, only while someone plays a recording with AI overlays on: up to a
  few KB per second of video played (more at higher speeds, in a crowd).
- Video, if the AI is on a different site from its source. Put the AI on the same LAN as the NVR (or CamWall, or
  the cameras), so analysis video never crosses the RF link. CamWall's relays and camera logins are offered only on
  a local LAN unless an admin allows them for this add-on.

## Configuration

`config.json` in the data folder:

| Key | Default | Meaning |
|---|---|---|
| `port` | 8090 | web port (`--port` wins) |
| `viewerUrl` | none | the address browsers use for the AI, if it differs from what CamWall uses |
| `backend` | `auto` | `auto`, `memryx`, `onnx` or `onnx-cpu` (`--backend` wins) |
| `ffmpeg` | found on the PATH | path to ffmpeg |
| `defaultProfile` | `event_space` | profile for new cameras (`event_space` or `restroom_area`) |
| `analyseNewCameras` | true | analyse cameras as CamWall adds them |
| `boxHistoryDays` | 7 | days of [box history](#box-history) for playback overlays; 0 keeps none |
| `mdns` / `mdnsName` | true / host name | mDNS announcement and its name |

## Development

`CAMWALL_AI_DEVCAMS` takes a JSON list of test inputs, `[{"id":"t1","name":"Test","url":"<file, rtsp:// or
lavfi:testsrc2=size=1280x720:rate=10>"}]`. The AI analyses them without pairing and treats requests from this
computer as an admin while it is not paired.

> **Never set `CAMWALL_AI_DEVCAMS` on a real install.** The test inputs replace real analysis, and the AI stays
> open to anyone on the AI computer until it is paired.

To run several installs on one computer, give each its own home and port:
`CamWallAI --home <folder> --port <n>`.
