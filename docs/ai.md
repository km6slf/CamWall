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
  2. **ONNX Runtime** with YOLOX-S (`models/yolox_s.onnx`) on a [GPU](#gpus) when there is one it can use, else the
     CPU. On Windows that is any DirectX 12 GPU (NVIDIA, AMD, Intel) through DirectML. `--backend onnx-cpu` forces
     the CPU.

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

## Body pose

The AI estimates body pose (17 keypoints: nose, eyes, ears, shoulders, elbows, wrists, hips, knees, ankles) for
tracked people with **RTMPose-S** (OpenMMLab MMPose, Apache-2.0; `models/rtmpose_s.onnx`, fetched by
`tools/get-models`). It is top-down: each person's box is cropped and estimated on its own. Three rules read poses:

- **Aggressive pose** (High): two people close enough to touch, and at least 3 fast arm movements (a wrist moving
  3 body heights a second or more relative to the person's shoulders, pointing at the other person) spread over 2 s
  or more within 4 s. Only keypoints seen with good confidence count, and only between poses at most 0.6 s apart.
- **Ring forming** (High): at least 5 people who each came half a body height or more closer to one point in the
  last 10 s now stand around it at a similar distance (0.6 to 4 body heights), have nearly stopped, and at least 70%
  of those whose facing the pose shows face the point, for 3 s.
- **Fallen person** (High): uses the torso angle from the pose when shoulders and hips are clearly seen (torso closer
  to horizontal than vertical, whole body in frame, nearly still for 30 s); otherwise the box-shape fallback.

These are written to avoid false alarms: on the test crowd and face clips (about 11 minutes) none of them fired.
They have not been tested on real fights or falls; start with the default sensitivity and review what they raise.

**Where it runs** (`"pose"` in `config.json`, or `CAMWALL_AI_POSE`): `auto` (default), `memryx`, `onnx`,
`onnx-cpu` or `off`.

- **MemryX MX3**: when `models/memryx/yolox_s_rtmpose_s.dfp` (YOLOX and RTMPose compiled into one DFP, so both share
  the module; see `src/CamWall.Ai/models/README.md`) and `memryx/rtmpose_s_post.onnx` are present. The DFP costs
  the detector about 14% of its capacity (219 to 188 frames a second with 8 streams). `auto` uses it when the detector
  is on the MX3. If the MX3 pose path keeps failing, the AI switches pose to ONNX Runtime and says so.
- **ONNX Runtime**: on the [GPU](#gpus) CamWall AI uses (DirectML, CUDA, CoreML), else the CPU. With the MX3
  running detection and no pose model on it, pose runs on the GPU while the MX3 keeps detection.

Measured per person (crop included): MX3 about 8 ms when a frame's people go together (17 ms for one alone),
DirectML about 9.5 ms on the test laptop's RTX 5070 Ti and 9.3 ms on its Intel Arc integrated GPU (20-25 ms on the
RTX while a language model server kept it busy), CPU 11-16 ms. See [GPUs](#gpus).

To keep the detector fast, poses run on their own thread, never on the detector's, and only where needed:
cameras whose profile has one of the three rules on; at most 6 people a frame, none under 40 pixels tall in the
analysed picture; every analysed frame while *Aggressive pose* is on, else once a second. When more people are in
view, people close to someone else come first, then those whose pose is oldest. When the detector is overloaded
(scheduler level 2) poses pause. Without a pose model the pose rules stay off and the Hardware page says why.

The Hardware page's *Pose* card and `GET /api/svc/health` (`pose`) show the backend, device, milliseconds a person,
people a second and how busy the pose worker is. CamWall's wall overlay draws each person's skeleton (thin lines in
the box's colour) from the `keypoints` in the live detections feed. The [language model](#language-model-event-descriptions-and-summaries)
gets posture counts (lying, crouching or kneeling, arms raised): counts only, no keypoints.

## GPUs

CamWall AI runs its ONNX models (the detector when the MemryX MX3 doesn't, pose, the face models, and later models)
on one GPU. The order is: the **MemryX MX3** first for detection (and pose, with the combined DFP), then the **best
GPU** (a discrete GPU before an integrated one, then the one with the most memory), then the **CPU**.

**Which ONNX Runtime each build carries:**

| Build | Package | GPUs it uses |
|---|---|---|
| Windows | `Microsoft.ML.OnnxRuntime.DirectML` (MIT) | any DirectX 12 GPU: NVIDIA, AMD, Intel, through DirectML |
| Linux | `Microsoft.ML.OnnxRuntime` (CPU) | none (CPU only) by default |
| Linux, CUDA build | `Microsoft.ML.OnnxRuntime.Gpu` | NVIDIA through CUDA 12 and cuDNN 9 (installed separately) |
| macOS | `Microsoft.ML.OnnxRuntime` | CoreML (Apple silicon GPU and Neural Engine) |

The CUDA build is made with `dotnet publish -c Release -r linux-x64 -p:CamWallOnnxRuntime=cuda` (the single-file
program grows from 66 MB to 357 MB, and the computer needs CUDA 12 and cuDNN 9). `CamWallOnnxRuntime` also takes
`cpu` or `directml`. The DirectML package's versions trail the CPU package (1.24 against 1.32 at the time of writing).
The Windows program is 68 MB with DirectML, 59 MB with the CPU package.

**Detection of the GPUs** doesn't depend on ONNX Runtime, so the Hardware page can say why a GPU is unused. Windows:
DXGI (name, vendor, dedicated memory, driver version; the adapter number is DirectML's `device_id`), skipping software
adapters and virtual displays. Linux: `/sys/bus/pci`, `lspci`, `/dev/dri` render nodes, `/proc/driver/nvidia` and
`nvidia-smi`. macOS: `system_profiler SPDisplaysDataType`. For NVIDIA GPUs it also notes whether the CUDA driver is
installed.

**Choosing a GPU** (`"gpu"` in `config.json`, or `CAMWALL_AI_GPU`, which wins): `auto` (default), an adapter number
as the Hardware page lists it (`"1"`), part of a name (`"nvidia"`, `"intel"`, `"arc"`), or `off` (the models run on
the CPU). Admins can change it on the Hardware page. It is saved in `config.json` and applies after a restart; the
page offers **Restart now**, as the web port setting does. On Linux with several NVIDIA GPUs the CUDA device number
follows `nvidia-smi`'s order; set `CUDA_DEVICE_ORDER=PCI_BUS_ID` for the service if they differ.

**The Hardware page's GPU table** lists each GPU: its name, vendor, memory and driver, what CamWall AI uses it for
(detection, pose, face models), or why it doesn't use it. For example: *not used: CamWall AI uses #1 NVIDIA GeForce
RTX 5070 Ti Laptop GPU*, *NVIDIA GeForce RTX 4070 found; this build has no CUDA runtime*, or *the MemryX MX3 runs
detection; this GPU runs pose*. It also shows the load:

- *CamWall AI load*: milliseconds of model runs a second, per model (hover for the breakdown). The models run side by
  side, so this can pass 1000.
- On Windows, from the *GPU Engine* performance counters: how busy the GPU is for CamWall AI alone and for every
  program, and the GPU memory in use. On Linux: `nvidia-smi` for NVIDIA and `gpu_busy_percent` for AMD.

**Measured** on a laptop with an NVIDIA RTX 5070 Ti Laptop GPU (driver 621.40) and an Intel Arc integrated GPU
(Core Ultra, driver 32.0.101.8826), DirectML 1.15 with ONNX Runtime 1.24, two cameras at 5 fps with the pose rules on,
5 minutes each, no errors:

| Device | Detection per frame | Frames a second (10 asked) | Capacity | Pose per person |
|---|---|---|---|---|
| Intel Arc iGPU (DirectML) | 39 ms | 9.7 | 26 frames/s | 9.3 ms |
| RTX 5070 Ti (DirectML), language model idle | 107 ms | 9.3 | 9.4 frames/s | 9.6 ms |
| RTX 5070 Ti (DirectML), Strata busy (90-100%) | 217 ms | 4.3 | 5.2 frames/s | 24 ms |
| CPU (24 threads, 8 a frame) | 162 ms | 3.8 | 6.4 frames/s | 16 ms |

On that laptop DirectML was slower on the RTX 5070 Ti than on the integrated GPU (the performance counters showed
the RTX 95% busy for CamWall AI alone, at full clocks), so check the Hardware page's numbers after choosing: the
automatic choice is the discrete GPU, and an admin can pick another. The GPU is often shared with a local language
model server (Strata, LM Studio, Ollama); both slow down when both are busy, as the third row shows. `GET /api/overview` (`hardware.gpus`, `hardware.gpu`) and `GET /api/svc/health` (`gpus`) carry the same list.

DirectML runs one frame at a time per model (two at once crashed), so the detector has one worker on DirectML.

## Where the AI gets its video

For each camera, the AI uses the first source that works:

1. the NVR's relay of the camera's own stream (no extra connection to the camera)
2. CamWall's relay (CamWall's existing camera connection)
3. the camera directly (RTSP)

If a source stops delivering for 10 seconds, the AI moves to the next one. When a better source comes back, it
switches back at a quiet moment, with no event open, or after 10 minutes at the latest. The AI's Status page shows
each camera's source.

**Which stream it detects on.** Each camera's profile has a **Detect on** choice:
- **Sub-stream** (the default): cheaper to decode, and enough for people at normal distances.
- **Main stream**: full resolution, so small or distant people are found more reliably, at the cost of more decoding.
  The same three sources are tried, using their main-stream relays. If none of them has the main stream, the
  sub-stream is used.

Face watch always uses the main stream. What the NVR records is set separately: in CamWall's camera editor, or on
the NVR's Status tab.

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

## Language model: event descriptions and summaries

CamWall AI can use a language model server on this computer or on the mesh to write a short description of each
Medium and High event, and a situational summary every few minutes. It is optional: without one, events carry the
rule's own sentence, as before. Admins set it up on the AI's **Language model** page.

### Supported servers

| Server | Default port | How CamWall AI lists models and what they can do |
|---|---|---|
| Strata | 8080 | `GET /v1/models` (identified by `owned_by: "strata"` or `/health`): loaded state, context length, image input |
| LM Studio | 1234 | `GET /api/v0/models`: `type` (`vlm` = vision; embedding models are left out), `state` (loaded or not), context length |
| Ollama | 11434 | `GET /api/tags`, `/api/ps` (loaded) and `POST /api/show` per model: `capabilities` (vision), context length, `remote_host` (cloud) |
| OpenAI-compatible (llama.cpp, vLLM...) | any | `GET /v1/models`; llama.cpp's `GET /props` for vision and context length |

All of them are called the same way, `POST /v1/chat/completions` (Ollama and LM Studio serve it too), with an
optional API key (stored encrypted, never shown again). Thinking models are asked not to think, so answers come
quickly. Requests never go through a system proxy. Listing models never loads or downloads one. What was found is
kept in `ai.db` (`ai_models`).

**Find** (also run when the page is first opened) looks for Strata, LM Studio and Ollama on their default ports on
this computer and on any other computers you list (names, addresses or `host:port`, e.g. a laptop on the mesh).
Something else answering on 8080 (llama.cpp's own server, say) shows as an OpenAI-compatible server. Each result
lists its models with their tags (vision, loaded, context, **CLOUD**) and a **Use this** button. You can also pick
the kind, type the address and press **List models**.

### Privacy guard

Event text, and pictures if you turn them on, stay on your network by default. A model is **CLOUD** when:

- its server's address is not on this network. Local means loopback, `10.0.0.0/8` (AREDN), `172.16.0.0/12`,
  `192.168.0.0/16`, `169.254.0.0/16`, `fc00::/7` or link-local IPv6, `localhost`, or a `*.local.mesh` name. A
  name is checked by what it resolves to; a name that doesn't resolve counts as off-network.
- Ollama reports a `remote_host` for it, or its name ends in `:cloud` (Ollama's cloud models run on ollama.com,
  even though Ollama itself is on this computer).

CamWall AI refuses to send anything to a CLOUD model. The refusal shows as the page's last error, and the event
keeps its rule text. An admin can tick **Allow models that send data off this network**. Do this only if the
deployment allows it. Every call to such a model is then written to `ai.log`.

### Event descriptions

With **Describe Medium and High events** on (the default once a model is chosen), each new Medium or High event is
queued with its facts: the alert and its rule, the camera, zone and profile, the scene text, the time, how long it
has lasted, how many tracks it involves, the people and vehicles in view and the fastest speeds. With **Send a
picture of the moment** on, and only for a model with vision, the analysed frame goes too, shrunk to at most 640 px.

The model is told to write one or two plain sentences, to treat the event as a behaviour alert for a person to
review, and never to guess anyone's identity, ethnicity, age, gender, health or intentions. The description is kept
with the event (`ai_json`), replaces the event's text on CamWall's wall and Alerts list (marked "AI description;
behaviour alert for a person to review"), and goes to the NVR's event list.

Detection never waits for the model. Requests are made one at a time, at most one every 2 seconds, with a 60-second
timeout. At most 20 wait; older ones, and any waiting more than 5 minutes, are skipped. If the model is slow,
unreachable or refused, the event simply keeps the rule's text.

### Summaries

Every 5, 10, 15 (default), 30 or 60 minutes on the clock, the AI summarises the period's events across all cameras:
counts by alert and camera, the High events (with their descriptions), review states, and the change from the
previous period. Periods without events are skipped. If the model can't be used, a facts-only summary is stored
instead. Summaries are kept 7 days, shown on the AI's Status page, and sent to the NVR, which shows them on the
running deployment's page. **Summarise now** writes one for the last period at once.

Optionally, each summary is also listed in CamWall's Alerts sidebar as a Low, logged-only event. CamWall files
every alert under a camera, so it appears under the period's busiest camera.

### Status

The page shows the server and model, whether it was reachable at the last check (every minute, `GET /v1/models`),
the last call's time, latency and tokens per second (from the server, or estimated), the queue length, how many
descriptions were written, kept the rule text or were refused, and the last error.

## Network and ports

| Direction | Port | What for |
|---|---|---|
| Inbound | TCP 8090 | web pages, service calls from CamWall and the NVR, live detections (`--port`, or `"port"` in `config.json`) |
| Inbound/outbound | UDP 5353 multicast (this network segment only) | mDNS: announces `_camwall-ai._tcp` so CamWall's **Find add-ons on this network** sees it. `"mdns": false` turns it off |
| Outbound | CamWall (8088) and the NVR (8089) | relays, events, signed service calls |
| Outbound | the cameras' RTSP (usually TCP 554) | only when no relay is available |
| Outbound | the language model server (Strata 8080, LM Studio 1234, Ollama 11434, or as set) | event descriptions and summaries, if set up |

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
| `pose` | `auto` | [body pose](#body-pose): `auto`, `memryx`, `onnx`, `onnx-cpu` or `off` (`CAMWALL_AI_POSE` wins) |
| `gpu` | `auto` | [the GPU for the ONNX models](#gpus): `auto`, an adapter number, part of a name, or `off` (`CAMWALL_AI_GPU` wins) |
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
