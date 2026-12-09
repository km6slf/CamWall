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

The installers start CamWall AI right away but don't set it to start with the computer (Windows: startup type Manual,
unless you tick **Start CamWall AI when Windows starts**; Linux: the unit isn't enabled). CamWall starts it when
CamWall starts ([Starting the add-ons with CamWall](addons.md#starting-the-add-ons-with-camwall)), and **Settings >
Add-ons > Start when this computer starts** in CamWall turns starting at boot on or off. On a Mac the launchd daemon
still starts with the Mac.

After installing, open `http://localhost:8090/` on the AI computer. It shows a pairing code. In CamWall, open
**Settings > Add-ons**, find CamWall AI (or type its address) and enter the code. Without a screen (Docker, a
server), `CamWallAI --pair-code` prints the code ([Add-ons](addons.md#pairing)). New cameras are analysed with
the *Event space* profile. Change the profile, frame rate and zones per camera on the AI's pages.

Data lives in `%ProgramData%\CamWallAI` (Windows), `/var/lib/camwall-ai` (Linux) or
`/Library/Application Support/CamWallAI` (macOS).

## Requirements

- **ffmpeg 6 or later** decodes the video. The AI uses hardware decoding (CUDA, Quick Sync, D3D11VA/DXVA2, VA-API, VideoToolbox)
  when a short test at startup passes. The Windows installer can install ffmpeg with winget. On Linux, install
  the `ffmpeg` package. The Docker image's ffmpeg is the distribution's (7.1 on Debian trixie).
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

Users with the *face search* permission can start a live **face watch** from CamWall: one person per watch (one or more photos),
checked on the cameras an admin marks as face watch cameras, with possible matches shown only to them. Its limits,
the legal notes and the setup are in [Face watch](face-watch.md). It needs the face models (YuNet and SFace,
`tools/get-models`) and decodes those cameras' main streams while a watch is active.

## Search

The AI's **Search** page (`/search.html`, linked from its header and from the NVR) finds people and vehicles in what
the cameras recorded: by text ("person in a white shirt with a backpack near the stage after 2pm"), by attribute chips
(colours, hat, bag), and, within an NVR deployment that allows it, **find this person everywhere** and **face search**.
It needs the SigLIP models (`tools/get-models`) and, for find-everywhere, the re-identification model. How it works,
its limits, retention and the NVR contracts: [Search](search.md).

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
GPU** (a discrete GPU before an integrated one, then the one with the most free memory), then the **CPU**.

**Which ONNX Runtime each build carries:**

| Build | Package | GPUs it uses |
|---|---|---|
| Windows | `Microsoft.ML.OnnxRuntime.DirectML` (MIT) | any DirectX 12 GPU: NVIDIA, AMD, Intel, through DirectML |
| Linux | `Microsoft.ML.OnnxRuntime` (CPU) | none (CPU only) by default |
| Linux, CUDA build | `Microsoft.ML.OnnxRuntime.Gpu` | NVIDIA through CUDA 12 and cuDNN 9 (installed separately) |
| Windows, OpenVINO build | `Intel.ML.OnnxRuntime.OpenVino` (MIT) | Intel GPUs (Arc, integrated) and NPUs, through OpenVINO |
| Linux, OpenVINO or MIGraphX build | an ONNX Runtime you supply (see below) | Intel GPUs through OpenVINO; AMD GPUs through ROCm's MIGraphX |
| macOS | `Microsoft.ML.OnnxRuntime` | CoreML (Apple silicon GPU and Neural Engine) |

The CUDA build is made with `dotnet publish -c Release -r linux-x64 -p:CamWallOnnxRuntime=cuda` (the single-file
program grows from 66 MB to 357 MB, and the computer needs CUDA 12 and cuDNN 9). `CamWallOnnxRuntime` also takes
`cpu` or `directml`. The DirectML package's versions trail the CPU package (1.24 against 1.32 at the time of writing).
The Windows program is 68 MB with DirectML, 59 MB with the CPU package.

### Intel and AMD GPUs on Linux (OpenVINO, MIGraphX)

The Linux builds use the CPU or, with the CUDA build, an NVIDIA GPU. For Intel and AMD GPUs, ONNX Runtime has the
OpenVINO and MIGraphX execution providers, and the managed API CamWall AI uses can append both. They aren't
published on NuGet for Linux: Intel's `Intel.ML.OnnxRuntime.OpenVino` (MIT) carries Windows x64 libraries only
(every version up to 1.24.1), and there is no MIGraphX or ROCm package for .NET at all. ONNX Runtime's own ROCm
provider was removed in 1.23 in favour of MIGraphX, which AMD ships for Python. So on Linux these builds take ONNX
Runtime from a folder that you provide:

- **OpenVINO** (Intel Arc, Arc Pro, Intel integrated GPUs and NPUs): the folder needs `libonnxruntime.so.1.x.y`,
  `libonnxruntime_providers_shared.so`, `libonnxruntime_providers_openvino.so` and the OpenVINO runtime with its
  plugins. The simplest source is the `onnxruntime-openvino` wheel on PyPI (MIT; ONNX Runtime 1.24.1 with OpenVINO
  2025.4.1 and its CPU, GPU and NPU plugins), which needs no Python: it is a zip file. Building ONNX Runtime with
  `--use_openvino --build_shared_lib` works too. The Intel GPU needs Intel's compute runtime (`intel-opencl-icd`,
  Level Zero); without it OpenVINO still runs the models on the CPU.

  The wheel route, on the Linux build machine (x64; the SHA-256 is PyPI's for this file):

      mkdir -p ~/ort-openvino && cd ~/ort-openvino
      whl=onnxruntime_openvino-1.24.1-cp313-cp313-manylinux_2_28_x86_64.whl
      curl -fLO https://files.pythonhosted.org/packages/08/07/f225999919f56506b603aaa3ff837ad563ab26f86906ed7fa7e5abcd849e/$whl
      echo "2c3bb73e68ac27f4891af8a595c1faf574ec68b772e6583c90a0b997a1822782  $whl" | sha256sum -c
      unzip -q -j -o $whl 'onnxruntime/capi/lib*.so*' -d lib
      # the wheel stores each library under several names; keep the ones the libraries ask for
      cd lib && rm -f libopenvino.so libopenvino.so.2025.4.1 libopenvino_c.so* libopenvino_onnx_frontend.so \
        libopenvino_onnx_frontend.so.2025.4.1 libtbb.so && mv libtbbmalloc.so libtbbmalloc.so.2 && cd ..
      cd /path/to/CamWall
      dotnet publish src/CamWall.Ai/CamWall.Ai.csproj -c Release -r linux-x64 -o dist/ai-linux-x64-openvino \
        -p:CamWallOnnxRuntime=openvino -p:CamWallOrtNative=$HOME/ort-openvino/lib -p:CamWallOrtVersion=1.24.1

  (`unzip` is in the `unzip` package; the wheel's other files, the Python binding among them, aren't needed. Any of
  the wheel's `cp3xx` manylinux files has the same libraries; the release's JSON at
  `https://pypi.org/pypi/onnxruntime-openvino/1.24.1/json` lists them with their SHA-256.) With a folder of your own:

      dotnet publish -c Release -r linux-x64 -p:CamWallOnnxRuntime=openvino -p:CamWallOrtNative=/path/to/lib -p:CamWallOrtVersion=1.24.1

- **MIGraphX** (AMD Radeon, Instinct, and APUs that ROCm supports, such as gfx1151): ROCm and MIGraphX installed, and
  ONNX Runtime built with `--use_migraphx`:

      dotnet publish -c Release -r linux-x64 -p:CamWallOnnxRuntime=migraphx -p:CamWallOrtNative=/path/to/lib -p:CamWallOrtVersion=1.24.1

`CamWallOrtVersion` is the ONNX Runtime version in that folder: the managed API must be the same version as the native
library. The folder's `.so*` files are copied **next to the program** in the publish folder (not packed into the
single-file program: ONNX Runtime loads its provider libraries, and OpenVINO its plugins, from its own folder), so
install the whole folder: for a .deb install, stop the service and copy the publish folder's contents over
`/opt/camwall-ai/` (`sudo systemctl stop camwall-ai && sudo cp -a dist/ai-linux-x64-openvino/. /opt/camwall-ai/ &&
sudo systemctl start camwall-ai`; a later .deb upgrade puts the CPU build back). The program maps ONNX Runtime's
library name to `libonnxruntime.so*` in its own folder (or the single-file extraction folder) itself, so no
`LD_LIBRARY_PATH` or links are needed. At start the log names the library and the providers it found, e.g.
`ONNX Runtime 1.24.1 from /opt/camwall-ai/libonnxruntime.so.1.24.1, providers: OpenVINOExecutionProvider,
CPUExecutionProvider`; if ONNX Runtime can't be loaded at all it logs `ERROR: ONNX Runtime could not be loaded` with
the files it tried, and no models run (not even on the CPU).

On Windows, `-p:CamWallOnnxRuntime=openvino` takes Intel's package from NuGet and needs nothing else (about 130 MB of
OpenVINO libraries). With OpenVINO, the chosen Intel GPU is OpenVINO's `GPU.0` (integrated) or `GPU.1` and on
(discrete, in PCI order); with any other GPU chosen (or none), OpenVINO picks its own device (`AUTO`: an Intel GPU or
NPU when there is one, else the CPU). MIGraphX takes AMD GPUs in PCI order. The OpenVINO build has been checked on
Windows (an Intel integrated GPU), on Linux with an Arc Pro B60 (the detector at 8.9 ms a frame against 76 ms on the
CPU), and in a Linux container without a GPU (the wheel route above; OpenVINO's CPU device). The MIGraphX build has
not been checked yet.

**Detection of the GPUs** doesn't depend on ONNX Runtime, so the Hardware page can say why a GPU is unused. Windows:
DXGI (name, vendor, dedicated memory, driver version; the adapter number is DirectML's `device_id`), skipping software
adapters and virtual displays. Linux: `/sys/bus/pci` (every display class: VGA, 3D and "Display controller", which
is how an AMD APU passed through to a virtual machine shows), `lspci`, `/dev/dri` render nodes, `/proc/driver/nvidia`
and `nvidia-smi`; VRAM from amdgpu's `mem_info_vram_total`, and for Intel's `xe` driver (Arc B, Arc Pro B60), which
has no such file, from its memory-region query on the render node (`DRM_IOCTL_XE_DEVICE_QUERY`; the VRAM in use is
only given to root, so it shows as unknown). macOS: `system_profiler SPDisplaysDataType`. For NVIDIA GPUs it also notes whether the CUDA driver
is installed.

**Integrated GPUs on Linux.** An AMD APU's VRAM is only the BIOS carve-out (often 512 MB to 4 GB), so the size alone
doesn't tell. A GPU is taken as integrated when it is a known AMD APU (Strix Halo, Strix Point, Krackan, Phoenix,
Hawk Point, Rembrandt, Raphael, Renoir, Van Gogh and others, by PCI device id), when its VRAM is under 1.5 GB, or
when amdgpu shows a small carve-out (16 GB or less) with a GTT at least 4 times larger and no memory chips of its own
(no `mem_info_vram_vendor`). Intel GPUs are integrated unless their device id is a discrete one (DG1, Arc A, Arc B
and Arc Pro, Flex, Ponte Vecchio). The shared memory (amdgpu's GTT) is shown next to the carve-out.

**Choosing a GPU** (`"gpu"` in `config.json`, or `CAMWALL_AI_GPU`, which wins): `auto` (default), a PCI location
(`"pci:04:00.0"`, bus:device.function), an adapter number as the Hardware page lists it (`"1"`), part of a name
(`"nvidia"`, `"intel"`, `"arc"`), or `off` (the models run on the CPU). Admins can change it on the Hardware page,
which saves the GPU's PCI location: Windows numbers the adapters differently for a service and for a signed-in user
(and adapter LUIDs change at every boot), so a number picked while looking at one could mean another card for the
other. Logs and the Hardware page name each GPU with its PCI location, for example `#1 NVIDIA GeForce RTX 5060 Ti
(PCI 04:00.0)`. It is saved in `config.json` and applies after a restart; the page offers **Restart now**, as the
web port setting does.

`auto` takes a discrete GPU before an integrated one, then the one with the most **free** memory when it starts
(Windows: the *GPU Adapter Memory* performance counters, every program; NVIDIA elsewhere: `nvidia-smi`; AMD on
Linux: `mem_info_vram_used`), so a card that another program (a language or video model server) mostly fills isn't
picked when an idle one is there. **Leave out of automatic** (`"gpuExclude"` in `config.json`, a list of PCI
locations, adapter numbers or parts of names, or `CAMWALL_AI_GPU_EXCLUDE="pci:03:00.0,RTX 4070"`, which wins) keeps
GPUs out of `auto` and name choices, for a card on a slow link or one kept for something else; a GPU chosen by PCI
location or number is used anyway. Numbers entered on the Hardware page are saved as PCI locations.

A virtual machine's own display adapter (QEMU/bochs VGA, virtio-gpu, QXL, VMware SVGA, Hyper-V, Cirrus, VirtualBox)
is listed as "virtual display (not usable)" and never chosen. On Linux, when the system's `pci.ids` is older than the
card and gives only a code name (Debian trixie calls the Arc Pro B60 "Battlemage G21 [Intel Graphics]"), CamWall AI
uses its own short list of current Intel Arc, AMD Radeon RX 7000/9000 and NVIDIA RTX 50 names.

CUDA device numbers follow PCI bus order (CamWall AI sets `CUDA_DEVICE_ORDER=PCI_BUS_ID` unless it is already set), as
`nvidia-smi` does; on Windows each DXGI adapter is matched to `nvidia-smi` by its PCI address. **Hardware decoding**
uses the same GPU as the models where ffmpeg can be told which: `-hwaccel_device` with the CUDA device number (cuda),
the DXGI adapter number (d3d11va) or the render node (vaapi). QSV and the others keep ffmpeg's default device, and the
log says so. If decoding on the chosen device fails its test, the default device is used.

**The Hardware page's GPU table** lists each GPU: its name, vendor, memory and driver, what CamWall AI uses it for
(detection, pose, face models), or why it doesn't use it. For example: *not used: CamWall AI uses #1 NVIDIA GeForce
RTX 5070 Ti Laptop GPU*, *NVIDIA GeForce RTX 4070 found; this build has no CUDA runtime*, or *the MemryX MX3 runs
detection; this GPU runs pose*. It also shows the load:

- *CamWall AI load*: milliseconds of model runs a second, per model (hover for the breakdown). The models run side by
  side, so this can pass 1000.
- On Windows, from the *GPU Engine* performance counters: how busy the GPU is for CamWall AI alone and for every
  program, and the GPU memory in use and free. On Linux: `nvidia-smi` for NVIDIA, and for AMD `gpu_busy_percent` and
  the VRAM and GTT in use. `gpu_busy_percent` sometimes reads 100% all the time (seen on an APU passed through to a
  virtual machine); a reading that stays at exactly 100% for a minute, or one that can't be read, shows as *unknown*
  with the reason, not as 100%.

**Measured** on a laptop with an NVIDIA RTX 5070 Ti Laptop GPU (12 GB, driver 621.40), an Intel Arc integrated GPU
and a 24-thread Core Ultra 9 275HX, DirectML with ONNX Runtime 1.24, after the fix that stops model threads spinning
(earlier figures, with the RTX at 107 ms a frame, came from that problem). Each model alone, median per run, with an
8 GB language model (Ternary Bonsai 2 27B in LM Studio) loaded on the RTX:

| Model | RTX 5070 Ti | Intel Arc iGPU | CPU (8 threads) |
|---|---|---|---|
| Detector (YOLOX-S 640) | 5.6 ms | 55 ms | 56 ms |
| Pose (RTMPose-S, per person) | 2.6 ms | 10 ms | 4.9 ms |
| Face detector (YuNet 640) | 1.3 ms | 8.4 ms | 2.6 ms |
| Face embedding (SFace) | 0.8 ms | 3.9 ms | 7.8 ms |
| Re-identification (OMZ 0277) | 4.8 ms | 20 ms | 9.1 ms |
| Search image encoder (SigLIP int8) | crashes | crashes | 32 ms |

In the running service with two cameras at 5 fps, all three reach the full 10 frames a second. Detection work: about
35 ms a second on the RTX, 360 ms a second on the Intel GPU, and about 800 ms a second on the CPU (CamWall AI then
uses about 28% of the CPU, 6% on a GPU). The automatic choice is the discrete GPU; an admin can pick another on the
Hardware page. A language model server on the same GPU needs most of its memory: with Bonsai (8 GB) and CamWall AI
both on the RTX, 11.2 of 12.2 GB were in use. **GPU memory, and how small a GPU will do.** Measured on the same laptop (Windows' per-process GPU memory counters):

| Part | GPU memory |
|---|---|
| CamWall AI: detector, pose, face and re-identification models | about 390 MB |
| CamWall AI's video decoding (NVDEC) | about 200 MB |
| CamWall NVR: each camera recorded with the GPU's encoder (NVENC) | about 145 MB |
| Windows desktop and other programs | about 300 MB |

| Language model (LM Studio, one request at a time) | 4k / 8k / 16k context | Context needed for 4-frame descriptions | Answer to one picture |
|---|---|---|---|
| Gemma 4 E2B (4.4 GB file) | 3.2 / 3.2 / 3.2 GB | 8k (about 3,800 tokens for 4 frames) | 1.7 s; weak at checking alerts |
| Gemma 4 12B (7.6 GB file) | 8.7 / 8.7 / 8.9 GB | 8k | 1.9 s; the most accurate of the three |
| Ternary Bonsai 2 27B (8.6 GB file) | 9.0 / 9.2 / 9.7 GB | 16k (about 8,300 tokens for 4 frames) | 3.8 s; a reasoning model: thinking is turned off |

Rough sizing for a deployment kit with a few cameras:

- **No language model**: any DirectX 12 GPU with 2 GB runs the vision models; even the CPU keeps up (see above).
- **4 GB**: the CamWall stack plus Gemma 4 E2B fits, just. Descriptions and summaries work; leave the High-alert
  double check off or treat it as a hint.
- **6-8 GB**: the stack plus a small vision model with room to spare; a 12B model does not fit.
- **12 GB**: the stack plus Gemma 4 12B at 8k (about 10 GB in all) or Bonsai 27B at 16k (about 10.6 GB).

Load one language model at a time, with one request slot (LM Studio's default of 4 parallel requests costs another
0.3 GB for Bonsai), and use at least the context in the table, or 4-frame descriptions fall back to fewer pictures.

`GET /api/overview` (`hardware.gpus`, `hardware.gpu`) and `GET /api/svc/health` (`gpus`) carry the same list.

DirectML runs one frame at a time per model (two at once crashed), so the detector has one worker on DirectML.

## Where the AI gets its video

For each camera, the AI uses the first source that works:

1. the NVR's relay of the camera's own stream (no extra connection to the camera)
2. CamWall's relay (CamWall's existing camera connection)
3. the camera directly (RTSP)

Each of them offers its sub stream when it has one, whatever order its relay list has; a source that only has the
camera's main stream goes after the others (for example the NVR recording only Main, while CamWall can relay Sub).
The main stream is used only when no source has a smaller one. Some cameras and hubs refuse extra main-stream readers
(a Reolink Home Hub answers "503 Exceed the number of main streams, please use small streams").

If a source that was working stops delivering for 25 seconds (10 seconds after its first 15 if it never delivered),
the AI moves to the next one; meanwhile the decoder reconnects, so a relay that restarts in a few seconds (answering
503 meanwhile) doesn't move the camera. A source that failed isn't tried again for 3 minutes, then 6, 12 and up to 30
minutes if it keeps failing (forgotten once the camera has run on a source for 10 minutes). When a better source is
back, the AI switches back at a quiet moment, with no event open, or after 10 minutes at the latest. A repeated
decoder error is logged once, then every 5 minutes with a count. The AI's Status page shows each camera's source.

**Hardware decoding problems.** If hardware decoding fails for a camera (NVDEC runs out of decode surfaces, which
ffmpeg warns about as "requires 37 decode surfaces, exceeding the hardware limit of 32" for some streams, or the
decoder reports hardware errors), that camera switches to software decoding until CamWall AI restarts, and the log
says so. Ordinary damaged-stream errors don't count, unless NVDEC has warned about its surfaces.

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

### Choosing a model for each deployment

There is no standard model. Hardware differs from one deployment to the next, so an admin chooses the server and
model for each deployment on the **Language model** page and presses **Test** before every deployment. Test sends a
one-word request, then runs the capability check below. The NVR's preflight reads the result from
`GET /api/svc/health` (`llm`, see [Service API](#service-api-behaviour-and-language-model)).

### Capability check

The check runs when the settings are saved and from **Test**, one request at a time:

1. **Metadata**: Ollama `POST /api/show` (`capabilities`, `<arch>.context_length`: the model's maximum) and
   `GET /api/ps` (`context_length`: the context Ollama runs the loaded model with, its `num_ctx`, which is what a
   request can use; read again after the probes, which load the model. CamWall AI calls Ollama's OpenAI-style `/v1`
   API, which can't set `num_ctx`: set `OLLAMA_CONTEXT_LENGTH` on the Ollama server, or a Modelfile, for a larger
   one); LM Studio `GET /api/v0/models` (`type: "vlm"`, `loaded_context_length`, else `max_context_length`); vLLM and other OpenAI-compatible servers `GET /v1/models` (`max_model_len`);
   llama.cpp and Strata `GET /props` (`modalities.vision`, `n_ctx`); Strata also `GET /health` (`images`).
2. **One picture**: a 64 x 64 picture of one colour; the model must name the colour.
3. **Several pictures**: 2, 4 and 8 pictures of different colours in one request; at least half must be named. It
   stops at the first failure.
4. **Video**: a 1-second MP4 as a `video_url` part; the model must name its colour. A server that ignores the part
   and answers anyway counts as no video.

The results (`accepts_video`, `max_images`, `context_len`, `avg_sec` = average seconds a request, and each step) are
kept per model in `ai.db` (`ai_models`) and shown under **What this model accepts**. An admin can override video and
pictures a request when the check is wrong for a server. `GET /api/llm/caps`; `POST /api/llm/caps {run: true}` or
`{acceptsVideo: auto|yes|no, maxImages: auto|0|1|2|4|8}`. `CamWallAI --llm-metadata <kind> <url> <model>` prints step 1.

### Event descriptions

With **Describe Medium and High events** on (the default once a model is chosen), each new Medium or High event is
queued with its facts: the alert and its rule, the camera, zone and profile, the scene text ("What's normal here"),
the profile's usual activity, the time, how long it has lasted, the tracks, people and vehicles in view and the
fastest speeds.

With **Send pictures of the event** on, and only for a model with vision, the event's pictures go too, in the best
form the model accepts (privacy masks are already blacked out):

| Tier | When | What is sent |
|---|---|---|
| Video | the model accepts video | a short MP4 clip of the event (from the 10-second buffer onwards) |
| Frames | 4 or more pictures a request | 4-8 numbered pictures with their UTC times: 2 from before the event (a 10-second in-memory buffer), the onset, the peak, the best crop of each main track, and 1 after |
| Storyboard | 1-3 pictures a request | the same pictures in one 2 x 3 grid with numbered panels |
| Text only | no vision | the facts alone |

Pictures go at most 384 px wide (320 px for the double check) and the storyboard at 960 x 360: a local vision model
takes far longer on big pictures (Strata with a 35B model on a laptop: 4-60 s for a 320 px frame, 40-160 s for 480 px,
depending on load). Each request is allowed its base time plus 30 s a picture (at most 5 minutes).

With **Number the people and vehicles** on, the event's tracks get thin numbered boxes; the model is asked for JSON
(`description`, `objects` by number), and the numbers match. A reply that is not JSON is retried once with a stricter
instruction; after that, plain text is used. A tier that fails (other than a timeout) falls back to the next one. The
pictures wait at most 12 seconds after the event starts (8 for High) so the "after" picture can be taken.
Development: `CAMWALL_AI_LLM_DUMP=<folder>` keeps a copy of every picture sent to the model.

The model is told to write one or two plain sentences, to treat the event as a behaviour alert for a person to
review, and never to guess anyone's identity, ethnicity, age, gender, health or intentions. The description is kept
with the event (`ai_json`), replaces the event's text on CamWall's wall and Alerts list, and goes to the NVR's event
list. Detection never waits for the model.

### High-alert double check

With **Double-check High alerts** on, every High event also gets a short yes/no question about its pictures, adapted
to the alert: "Is there physical aggression?", "Is a person lying on the ground?", "Are people standing in a ring
around someone?", "Is a vehicle inside a restricted area?" and so on, answered *yes*, *no* or *unclear*. The answer is
shown beside the alert in CamWall AI's events, the NVR's event list and CamWall's Alerts sidebar ("AI double check
(Is there physical aggression?): no."). It never hides, lowers or closes an alert. Stored as `ai_json.check`
`{question, answer, raw, model, tier, images, latencyMs, utc}`.

### Summaries

Every 5, 10, 15 (default), 30 or 60 minutes on the clock, the AI summarises the period's events across all cameras:
counts by alert and camera, up to 30 events (High first) with their descriptions and double checks, review states and
the change from the previous period. The summary cites events by id, `[ai-...]`; the AI pages show them as links.
A period without events gets a one-line "No activity from 14:00 to 14:15." without calling the model. If the model
can't be used, a facts-only summary is stored instead. If a periodic summary took more than half its period, the
Language model page says so (choose a longer period or a faster model).

**Hourly roll-ups and shift summaries.** With a period under an hour, each full hour also gets an hourly roll-up
written only from that hour's period summaries. A shift summary is written only from the hourly roll-ups (made on
the spot from the period summaries, or from the events when none exist), so each level reads only the level below.
Every level cites event ids. Summaries are kept 7 days, shown on the AI's Status page and sent to the NVR (levels
`5min` ... `60min`, `hourly`).

**Summarize the last N minutes** (Status and Events tabs, any signed-in user; `POST /api/assist/summarize
{minutes}`): up to an hour from the events, longer as a shift summary.

### Questions

The **Ask about the events** box (Status and Events tabs; `POST /api/assist/ask {question, tz}`) answers questions
such as "what happened at the restroom area after 21:00?" from the stored events and summaries. The time window comes
from the question (after/before/between clock times, the last N minutes or hours, today, yesterday; otherwise the
last 24 hours), and words such as fall, fight, crowd, vehicle or lingering, camera names and zone names narrow the
events. The answer cites event ids, shown as links to the events. With no matching events the answer says so
without calling the model.

### Status

The page shows the server and model, whether it was reachable at the last check (every minute, `GET /v1/models`),
the last call's time, latency and tokens per second (from the server, or estimated), the queue length, how many
descriptions were written, kept the rule text or were refused, the last error, what the model accepts, and the
slow-summary warning.

### Service API (behaviour and language model)

Signed calls (CamWall's add-on signing):

- `GET /api/svc/health` adds `llm`: `{configured, kind, url, model, reachable, capabilities: {acceptsVideo,
  maxImages, contextLength, avgSeconds, checked, checkedUtc}}` (`capabilities` is null with no model).
- `POST /api/svc/shift-summary {deployment, name, fromUtc, toUtc, tz}` (NVR or CamWall) ->
  `{ok, text, eventIds: [...], hourly: [{fromUtc, toUtc, text}], model, error}`. Times are the caller's clock (the
  AI converts with the pairing's clock offset); `tz` is an IANA zone (else the AI's local zone). The answer comes
  within 5 minutes: hours that can't be rolled up in time fall back to facts.
- `POST /api/svc/ask {question, tz, fromUtc?, toUtc?}` -> the same answer as the Questions box.

## Event profiles

Each camera has one profile. Its alerts, and the zones its rules read:

| Profile | Usual activity | Alerts (severity) | Zones |
|---|---|---|---|
| Event space | people walking in all directions, groups at booths | Aggressive pose (High), Ring forming (High), Scatter (High), Fallen person (High), Density change (Medium), Group running (Medium), Single runner (Low, logged) | Zone (density per zone) |
| Restroom area | queues, waiting, single people in and out | Medical emergency (High), Behind the units (Medium), Lingering (Medium), Tipping or damage (Medium), Following in (Low), After hours (Medium) | Door, Unit outline, Out of sight, Zone (near the units) |
| Parade route | crowds along the route, marchers moving along it | Crowd surge onto route (High), Scatter (High), Fallen person (High) | Route |
| Race course and finish | runners in one direction, spectators at the sides | Fallen runner (High), Wrong-way runner (Medium), Crowd crossing course (Medium) | Route |
| Shelter entrance | people arriving and leaving, short waits | Aggressive pose (High), Lingering at night (Medium), Fallen person (High) | Zone (entrance) |
| Staging and parking | vehicles arriving and parking, crews walking | People after hours (Medium), Vehicle in restricted zone (High) | Restricted |
| Perimeter at night | nobody | Person or vehicle (High) | Zone (optional) |

The newer rules:

- **Crowd surge onto route**: 4 or more people (sensitivity-scaled, never under 3) who stood outside every Route zone
  for 1.5 s or more step onto it within 5 s.
- **Wrong-way runner**: someone on the course moving at 1 body height a second or more against the course direction
  for 2 s. The direction is the **Runners go** setting, or learned from the runners (known after 30 fast samples).
- **Crowd crossing course**: 3 or more people step onto the course within 10 s, not counting those moving with the
  flow.
- **Fallen runner**: the fallen-person rule inside Route zones, after 10 s (setting).
- **Lingering at night**: one person in view (or in a Zone) more than 10 minutes during the night hours (default
  22:00-06:00).
- **People after hours**: anyone on foot outside the opening hours (seen 3 s or more).
- **Vehicle in restricted zone**: a car, truck, bus or motorcycle in a Restricted zone for 2 s.
- **Person or vehicle**: any person, or any vehicle that moves, in view (or in a Zone), within the watch hours if set.
- **Tipping or damage** (restroom area): each Unit outline (or door zone) keeps a picture signature (edge directions
  and an 8 x 8 grid) learned over the first 10 checks; a change of 0.25 or more held for 3 s raises the alert, while
  nobody stands in front of it. A change that lasts a minute becomes the new usual look.

The Restroom area profile shows a notice when chosen: aim the camera so restroom interiors are never visible (only
the outside of the units, the doors and the area around them), and follow the local rules on camera placement near
restrooms.

**Recent-activity comparison** (Density change): the last 45 s against the median of the last 10 minutes, per zone.
Learning pauses while a High alert is open, so an incident does not become the new normal. With nobody in view the
rules still tick once a second, so a quiet scene learns its baseline too.

**Cool-down**: an alert in the same zone does not open a new event until 2 minutes after its last hit; an event
closes 30 s after its last hit.

### Privacy masks

Draw a **Privacy mask** zone over anything that must never be analysed or sent: a window into a home, a restroom
door that opens inwards. Masked areas are blacked out in every picture as it is decoded, before detection, poses,
face watch, snapshots, event pictures and anything sent to the language model. A tracked person whose box is
mostly inside a mask can be told with `PrivacyMask.Covers` (used to keep crops for search out of masked areas). When a
camera's masks change, pictures buffered from before are dropped.

### Describe this scene

On the profile page, **Describe this scene** sends one picture (masks blacked out) to the language model with the
profile's usual activity, and gets back a short description and suggested zones for the profile (`POST
/api/assist/scene?cam=`, *manage analysis*). **Use this text** puts the description into **What's normal here**
(used in every later prompt for the camera). Suggested zones are drawn dashed; drag their corners to adjust them,
then **Accept** or **Discard** each one. Nothing is saved until **Save**.

### Self-test

`CamWallAI --selftest [--selftest-out <folder>]` drives the real tracker, rules and event builder with synthetic
people, vehicles and poses on a simulated clock and checks every alert both ways (it fires for the behaviour and stays
quiet for a look-alike), the recent-activity comparison and its pause, cool-downs, sensitivity, privacy masks, the
storyboard and numbered boxes, JSON replies, citations and question time windows. It prints a table and exits with the
number of failures. With `--selftest-out` it writes the storyboard and a masked frame as PNG.

`CamWallAI --timing-test [bar | <url>] [seconds] [fps] [--no-hw | --hw <name>]` checks frame times: it decodes a
"moving bar" picture whose position is the time it was made, through the real decoder, and prints the stamp error
(stamp minus when the frame was made). `bar` makes the picture locally; to test a camera-like path, publish the same
picture to an RTSP server (the command is in `TimingTest.cs`). Frames are stamped with when their packets came off
the network, the way CamWall and the NVR stamp their video, so the error is the source's own encode and network
delay (tens of milliseconds), whatever the decoder holds back.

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

`config.json` in the data folder (the Windows installer creates one with the defaults):

| Key | Default | Meaning |
|---|---|---|
| `port` | 8090 | web port (`--port` wins) |
| `viewerUrl` | none | the address browsers use for the AI, if it differs from what CamWall uses |
| `backend` | `auto` | `auto`, `memryx`, `onnx` or `onnx-cpu` (`--backend` wins) |
| `pose` | `auto` | [body pose](#body-pose): `auto`, `memryx`, `onnx`, `onnx-cpu` or `off` (`CAMWALL_AI_POSE` wins) |
| `gpu` | `auto` | [the GPU for the ONNX models](#gpus): `auto`, a PCI location (`pci:04:00.0`), an adapter number, part of a name, or `off` (`CAMWALL_AI_GPU` wins) |
| `gpuExclude` | none | GPUs (PCI locations, adapter numbers or parts of names) that `auto` never picks (`CAMWALL_AI_GPU_EXCLUDE` wins) |
| `ffmpeg` | searched for | path to ffmpeg; one this account can't open or run is logged and skipped (see [finding ffmpeg](install-windows.md#ffmpeg)) |
| `defaultProfile` | `event_space` | profile for new cameras (`event_space` or `restroom_area`) |
| `analyseNewCameras` | true | analyse cameras as CamWall adds them |
| `boxHistoryDays` | 7 | days of [box history](#box-history) for playback overlays; 0 keeps none |
| `search` | `auto` | [search](search.md) models: `auto`, `onnx`, `onnx-cpu` or `off` (`CAMWALL_AI_SEARCH` wins) |
| `reid` / `reidModel` | `auto` / `person-reidentification-retail-0277.onnx` | find-everywhere model: `auto`, `onnx`, `onnx-cpu`, `off`; another ONNX file in `models/` |
| `searchCropsPerFrame` | 8 | most search crops taken from one frame of one camera |
| `searchKeepDays` | 31 | with an NVR, the backstop age at which search crops and faces are deleted (the NVR's retention calls come first) |
| `mdns` / `mdnsName` | true / host name | mDNS announcement and its name |

## Development

`CAMWALL_AI_DEVCAMS` takes a JSON list of test inputs, `[{"id":"t1","name":"Test","url":"<file, rtsp:// or
lavfi:testsrc2=size=1280x720:rate=10>"}]`. The AI analyses them without pairing and treats requests from this
computer as an admin while it is not paired.

> **Never set `CAMWALL_AI_DEVCAMS` on a real install.** The test inputs replace real analysis, and the AI stays
> open to anyone on the AI computer until it is paired.

To run several installs on one computer, give each its own home and port:
`CamWallAI --home <folder> --port <n>`.
