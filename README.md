# CamWall

![CamWall showing eight live cameras: Caltrans traffic cameras and simulated test feeds, streaming AV1 at about 100–140 kbit/s per tile](docs/images/camera-wall.png)
**A web camera wall with PTZ control for IP cameras on home networks and AREDN meshes.**

CamWall runs on one computer and shows all your IP cameras on a web page that any browser (PC, Mac, phone,
tablet) can open. It was built for amateur-radio emergency communications groups that put cameras on
[AREDN](https://www.arednmesh.org/) mesh networks, where bandwidth is scarce, and works just as well on an
ordinary LAN.

- **Finds cameras for you**: on an AREDN mesh it watches the node's host list and adds every camera it can log
  into; on any network it can inspect an address or scan a range (like Blue Iris's "find/inspect").
- **Any camera with a picture**: ONVIF cameras (most IP cameras), RTSP-only cameras, MJPEG streams, or any snapshot URL,
  with make and model templates for the common brands ([docs/cameras.md](docs/cameras.md)).
- **Pan/tilt/zoom** with presets, for ONVIF PTZ cameras.
- **Bandwidth-aware**: per-camera speed (gentle snapshots for radio links, fast snapshots, or live), each
  viewer's browser gets the most compact video its hardware can decode (**AV1**, then **H.265**, then **H.264**,
  else JPEG pictures), and one connection per viewer carries the whole wall. A full-screen 1080p AV1 view uses
  about 1.3 Mbit/s; a wall tile about 0.1 Mbit/s.
- **Camera links and snapshots**: a link opens one camera directly (handy as an AREDN advertised service);
  "Save snapshot" downloads a full-resolution picture stamped with camera name and time.
- **Accounts**: admins (everything) and viewers (watch, optionally move cameras). Until the first admin exists,
  only the CamWall computer itself can open CamWall.
- **Network controls**: choose who may connect (this computer only, or chosen networks such as your LAN, the
  mesh's 10.x addresses or a VPN), the port, and the operating system's firewall rule, all from Settings.
- **Camera clocks**: shows how far each camera's clock is off, sets it right (even cameras months off after
  sitting in storage), can serve time to cameras on UDP 123, and confirms its own time from the computer's time sync or an
  operator's phone when offline. Every reading is logged so recordings can be corrected later.
- **AREDN setup assistant** that checks your node and tells you exactly what to enter for mesh users to reach it,
  and a `camwall.local` name for the LAN.

Runs on **Windows 10/11, Linux (x64 and ARM64, including Raspberry Pi) and macOS**, or in **Docker**.

> **No recording or playback.** CamWall is a live viewer: to stay lightweight it doesn't record video or play
> back past footage. The only thing it saves is a single picture when a viewer clicks "Save snapshot", and that
> goes to the viewer's own device. If you need recordings, make sure each camera has its own storage (such as a
> microSD card) or records to an NVR or NAS, and set it to record as your application requires: continuously,
> on motion, or on a schedule.

## Download

**New in 2.2:** add-ons. CamWall can pair with **CamWall NVR**, which records and plays back, and **CamWall AI**,
which raises events, draws overlays and searches. You pair them in Settings > Add-ons, and CamWall stays the hub
for cameras and accounts. Live video now uses the best codec your hardware encodes (AV1 where possible) and has a
small tier for mesh viewers. See [Add-ons](docs/addons.md) and the [changelog](CHANGELOG.md). To upgrade, install the new version over the old one: settings, cameras and accounts are kept.

Get the files from the **[latest release](https://github.com/km6slf/CamWall/releases/latest)**. Every download
is self-contained: no .NET or other runtime to install first (ffmpeg, for video, is optional and separate).

| File | For | What it is |
|---|---|---|
| `CamWall-2.2.4-windows-x64-setup.exe` | Windows 10 (1809+) / 11, 64-bit | **Installer.** Runs CamWall as a Windows service, sets up the firewall rule and network helper, adds Start menu shortcuts, and can install ffmpeg. Recommended for Windows. |
| `CamWall-2.2.4-windows-x64-portable.zip` | Windows 10 / 11, 64-bit | **Portable copy**, no installation: unzip anywhere (even a USB stick) and run `CamWall.cmd`. Runs while you're logged in. |
| `camwall_2.2.4_amd64.deb` | Debian 11+, Ubuntu 20.04+, Linux Mint (x64 PCs) | **Debian package**: installs the `camwall` service, account and firewall helper. |
| `camwall_2.2.4_arm64.deb` | Raspberry Pi OS 64-bit (Pi 4/5), Ubuntu/Debian on ARM64 | The same for ARM64 boards. |
| `camwall-2.2.4-linux-x64.tar.gz` | Other x64 Linux with systemd (Fedora, RHEL/Alma/Rocky, Arch...) | **Tarball** with `install.sh`, which does what the .deb does. |
| `camwall-2.2.4-linux-arm64.tar.gz` | Other ARM64 Linux with systemd | The same for ARM64. |
| `camwall-2.2.4-macos-arm64.tar.gz` | macOS 14+ on Apple silicon (M1 and later) | **Tarball** with `install.sh` (background service via launchd). Not yet tested on a Mac. |
| `camwall-2.2.4-macos-x64.tar.gz` | macOS 14+ on Intel Macs | The same for Intel Macs. Not yet tested on a Mac. |
| `SHA256SUMS.txt` | all | Checksums to verify the downloads (`sha256sum -c SHA256SUMS.txt`, or `Get-FileHash` on Windows). |

The add-ons have their own files in the same release, named the same way (`CamWallNVR-...`, `camwall-nvr_...`,
`CamWallAI-...`, `camwall-ai_...`). CamWall AI's are about 320 MB because they include its models.

Not sure which Linux file? Run `uname -m`: `x86_64` means x64, `aarch64` means ARM64. (32-bit Raspberry Pi OS
isn't supported.)

## Quick start

| System | Install |
|---|---|
| **Windows** | Run `CamWall-2.2.4-windows-x64-setup.exe` ([details](docs/install-windows.md)) |
| **Windows, no install** | Unzip the portable zip, run `CamWall.cmd` |
| **Debian / Ubuntu / Raspberry Pi OS** | `sudo apt install ./camwall_2.2.4_amd64.deb` (or `_arm64.deb`) ([details](docs/install-linux.md)) |
| **Other Linux** | `tar xzf camwall-2.2.4-linux-x64.tar.gz && cd camwall-2.2.4-linux-x64 && sudo ./install.sh` |
| **macOS** | `tar xzf camwall-2.2.4-macos-arm64.tar.gz && cd camwall-2.2.4-macos-arm64 && sudo ./install.sh` ([details](docs/install-macos.md)) |
| **Docker** | see [Docker](#docker) below |

Then open **http://localhost:8088/** on that computer, create the admin account (Settings > Users), and add
cameras (Settings > Find cameras). On a computer without a screen, create the admin from a terminal:
`sudo -u camwall camwall --reset-admin <name>` (Linux), then restart CamWall.

**Starting with the computer.** CamWall and its add-ons start right after installing, but not when the computer
starts, unless you turn that on: tick **Start CamWall when Windows starts** in the installer, or use **Settings >
Add-ons > Start when this computer starts** (one switch each for CamWall and the add-ons on that computer). On Linux
that runs `systemctl enable`; by hand: `sudo systemctl enable camwall`. Upgrades keep the choice. Docker containers
likewise restart with the computer only with `--restart unless-stopped`.

For live video, install **ffmpeg** (the Windows installer offers to; `sudo apt install ffmpeg`;
`brew install ffmpeg`). Without it CamWall still works, with pictures instead of video.

## Docker

Ready-made images of each release are on Docker Hub, for x64 and ARM64 (Raspberry Pi 4/5):
[`km6slf/camwall`](https://hub.docker.com/r/km6slf/camwall),
[`km6slf/camwall-nvr`](https://hub.docker.com/r/km6slf/camwall-nvr) and
[`km6slf/camwall-ai`](https://hub.docker.com/r/km6slf/camwall-ai). They are separate images; to run all three:

```sh
curl -fsSLO https://raw.githubusercontent.com/km6slf/CamWall/main/packaging/docker/docker-compose.hub.yml
docker compose -f docker-compose.hub.yml up -d          # or name the ones you want: ... up -d camwall camwall-nvr
docker exec -it camwall /opt/camwall/CamWall --reset-admin admin    # create the admin account (no terminal: see below)
docker restart camwall
```

Before the first start, set `TZ` in the file to your time zone. To keep CamWall and the NVR from ever setting camera
clocks, uncomment `CAMWALL_CLOCK_SYNC: "false"` there. For GPU video, uncomment the `devices:` and `group_add:` lines.

Or only the camera wall:

```sh
docker run -d --name camwall --network host -e TZ=America/Los_Angeles -v camwall-data:/var/lib/camwall km6slf/camwall
```

Open `http://<host address>:8088/` and log in. The images are built by GitHub Actions from each release's files,
checked against its `SHA256SUMS.txt`. To build the image yourself instead:
`docker build -t camwall https://github.com/km6slf/CamWall.git#main:packaging/docker`.

- **Starting with the computer**: the containers don't start again when the computer or Docker restarts unless you
  ask for it: add `--restart unless-stopped` (or `restart: unless-stopped` in the compose file).
- `--network host` lets CamWall find cameras (ONVIF discovery, the AREDN node) and announce `camwall.local`;
  with `-p 8088:8088` instead, viewing works but camera scanning doesn't.
- Settings, cameras and accounts are kept in the `camwall-data` volume.
- The image includes ffmpeg (software video encoding) and the Intel/AMD VA-API drivers. For GPU encoding on
  Intel/AMD add
  `--device /dev/dri --group-add $(getent group render | cut -d: -f3) --group-add $(getent group video | cut -d: -f3)`;
  on NVIDIA add `--gpus all` with the NVIDIA Container Toolkit.
- Containers use UTC unless `TZ` is set: the compose file sets it; with `docker run` add `-e TZ=America/Los_Angeles`
  (your zone). Mounting `/etc/localtime`
  doesn't work in these images: .NET reads the zone's name, which stays UTC.
- Without a terminal, pipe the admin password twice:
  `printf 'pw\npw\n' | docker exec -i camwall /opt/camwall/CamWall --reset-admin admin`.
- Open TCP 8088 in the host's firewall if it runs one: the container doesn't change it. If 8088 is taken, CamWall
  uses 8098 (`docker logs camwall` says so).
- To build from source instead (no .NET needed on the host), see [Building from source](#building-from-source).

More in [docs/install-docker.md](docs/install-docker.md).

## Add-ons

CamWall 2.2 pairs with two optional add-ons. Each is a separate install, on the same computer or another one:

- **[CamWall NVR](docs/nvr.md)** records cameras, AV1 in hardware where it can, and plays them back on a
  timeline. It exports clips with burned-in stamps, keeps the camera clocks while it is paired, and runs
  **deployments**: preflight, recording plans (Sub stream on the NVR, main stream on the camera's SD card), SD-card
  import with time correction, close-out with an evidence package and an **ICS 214** draft, and **Export to USB**
  then delete, so volunteer groups can hand data to the served agency.
- **[CamWall AI](docs/ai.md)** detects and tracks people with a MemryX MX3 or ONNX Runtime. It raises events
  (fallen person, group running, someone behind the units, ...) and draws live overlays on CamWall's tiles. With
  [face watch](docs/face-watch.md), users with *face search* can watch entrance cameras for one person, such as a
  missing child at an event, and confirm each possible match. [Search](docs/search.md) finds people in recordings
  by description ("red top"), by appearance across cameras, or by face from admin-supplied photos, with face
  search governed by a per-deployment jurisdiction setting. An optional self-hosted language model (Ollama,
  LM Studio, vLLM) describes events, double-checks High alerts and writes hourly and shift summaries. It runs on a
  MemryX MX3, a GPU (DirectML on Windows, CUDA build on Linux) or the CPU; see [GPU sizing](docs/ai.md).

CamWall stays the hub for cameras and accounts. Pair the add-ons in **Settings > Add-ons**. See
[Add-ons](docs/addons.md) for pairing, permissions, relays and what crosses a radio link.

Starting CamWall also starts the add-ons installed on the same computer that aren't running yet (their service, or a
portable copy unpacked next to CamWall's folder), from the first start, before they are paired. Add-ons on other
computers are left alone. Turn it off in **Settings > Add-ons**; see
[Starting the add-ons with CamWall](docs/addons.md#starting-the-add-ons-with-camwall).

## Building from source

To build CamWall and its add-ons yourself, for example to test changes, use `main` (or another branch). There
are three ways: with the .NET SDK, with Docker only, or as Windows installers. What changed after each test round is in the [changelog](CHANGELOG.md).

### With the .NET SDK

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), [ffmpeg](https://ffmpeg.org/) 5.1 or later on the
PATH, and git. Fetching the AI models also needs `curl` and `unzip`, and the re-identification model needs Python 3
with numpy and onnx for its conversion (without them the build still works, with a warning, and find-everywhere
compares appearance instead):

```sh
sudo apt install curl unzip python3-numpy python3-onnx    # Debian, Ubuntu (pip refuses to install there)
python3 -m venv ~/cw-venv && ~/cw-venv/bin/pip install numpy onnx && . ~/cw-venv/bin/activate   # other systems
pip install numpy onnx                                    # Windows
```

```sh
git clone https://github.com/km6slf/CamWall.git
cd CamWall
git pull                                        # later, to update
```

CamWall AI needs its model files (not kept in git). Fetch them once:

```sh
sh src/CamWall.Ai/tools/get-models.sh                     # Linux, macOS
powershell -File src\CamWall.Ai\tools\get-models.ps1      # Windows
```

Run each program with its own home folder (settings, accounts and keys live there, outside the repository):

```sh
dotnet run -c Release --project src/CamWall     -- --home ./devhome         # http://localhost:8088/
dotnet run -c Release --project src/CamWall.Nvr -- --home ./devhome-nvr     # http://localhost:8089/
dotnet run -c Release --project src/CamWall.Ai  -- --home ./devhome-ai      # http://localhost:8090/
```

The built programs are `CamWall`, `CamWallNVR` and `CamWallAI` (`.exe` on Windows), in
`src/CamWall/bin/Release/net10.0/`, `src/CamWall.Nvr/bin/Release/net10.0/` and `src/CamWall.Ai/bin/Release/net10.0/`.
CamWall doesn't look for the add-ons in those build folders, so start them yourself as above, or name them in the
dev home's `config.json` (`"addonPrograms"`, see [Add-ons](docs/addons.md#starting-the-add-ons-with-camwall)) and
CamWall starts them with their own `--home`. `CamWall --selftest` runs the tests of those start rules.
The models are copied there when CamWall AI is built, so if you fetch them after a build and start `CamWallAI`
directly, build CamWall AI again first (`dotnet build -c Release src/CamWall.Ai`). `dotnet run` builds anyway.

**Windows firewall:** the first time each program listens on the network, Windows asks whether to allow it. If you
accept, Windows adds inbound **Allow** rules for that program (often for Private and Public networks), and they stay
after you delete the build. For test runs, choose **Cancel**, or allow Private networks only. To remove the rules
later, in an administrator PowerShell:

```powershell
Get-NetFirewallRule -DisplayName camwall*.exe | Remove-NetFirewallRule
```

### With Docker only

No .NET needed on the host: the `.src` Dockerfiles build from source inside the .NET SDK image (the AI one also
fetches the models):

```sh
B=https://github.com/km6slf/CamWall.git#main
docker build -f packaging/docker/Dockerfile.src     -t camwall     "$B"
docker build -f packaging/docker/Dockerfile.nvr.src -t camwall-nvr "$B"
docker build -f packaging/docker/Dockerfile.ai.src  -t camwall-ai  "$B"
R=$(getent group render | cut -d: -f3); V=$(getent group video | cut -d: -f3)   # for Intel/AMD GPUs
TZ=America/Los_Angeles   # your time zone (a mounted /etc/localtime doesn't reach .NET in these images)
docker run -d --name camwall     --network host -e TZ=$TZ --device /dev/dri --group-add $R --group-add $V \
  -v camwall-data:/var/lib/camwall camwall
docker run -d --name camwall-nvr --network host -e TZ=$TZ --device /dev/dri --group-add $R --group-add $V \
  -v camwall-nvr-data:/var/lib/camwall-nvr camwall-nvr
docker run -d --name camwall-ai  --network host -e TZ=$TZ --device /dev/dri --group-add $R --group-add $V \
  -v camwall-ai-data:/var/lib/camwall-ai camwall-ai
docker exec -it camwall /opt/camwall/CamWall --reset-admin admin && docker restart camwall
```

Leave out `--device` and `--group-add` on a host without an Intel/AMD GPU. The AI uses the GPU to decode video (its
models run on the CPU in this image). The NVR's volume gets a `config.json` (from `config.example.json`) on its first
start, as the .deb does. From a clone, use `.` instead of `"$B"`.
The add-ons' compose files (`packaging/docker/docker-compose.nvr.yml`, `docker-compose.ai.yml`) build the same way.
See [docs/install-docker.md](docs/install-docker.md) for NVIDIA, time zones and ports.

### As Windows installers

To test the installed services rather than a build folder, build the installers on Windows with
[Inno Setup 6](https://jrsoftware.org/isdl.php):

```powershell
powershell -ExecutionPolicy Bypass -File packaging\windowsuild.ps1 -Product All    # writes dist\*-setup.exe
```

Install CamWall first with **Install ffmpeg** ticked: it puts a copy of ffmpeg in `C:\Program Files\CamWall ffmpeg`
that all three services can run, and the NVR and AI installers reuse it. Each program runs as a Windows service
under its own account, with its data in `C:\ProgramData\CamWall`, `CamWallNVR` or `CamWallAI`.

### Then

Create the admin in CamWall, pair the NVR and CamWall AI in **Settings > Add-ons**, and add cameras. The add-ons
can run on other computers: give CamWall their address when pairing. Notes for test hosts:

- **No cameras?** [tools/sim-cameras](tools/sim-cameras/README.md) publishes a few simulated RTSP cameras with
  mediamtx and ffmpeg. Add them in CamWall with **Add by URL** (`rtsp://<host>:8554/<path>`).
- **GPU:** Windows builds use DirectML (any DirectX 12 GPU: NVIDIA, AMD, Intel Arc); `-p:CamWallOnnxRuntime=openvino`
  builds for Intel with OpenVINO instead. Linux builds use the CPU by default; `-p:CamWallOnnxRuntime=cuda` builds
  for NVIDIA with CUDA (it needs CUDA 12 and cuDNN 9), and OpenVINO (Intel) or MIGraphX (AMD) need ONNX Runtime
  libraries you supply. For Intel on Linux, the `onnxruntime-openvino` package from PyPI has them ready:
  [docs/ai.md](docs/ai.md) has the commands (tested on an Arc Pro B60: 8.9 ms per frame against 76 ms on the CPU). CamWall AI's Hardware page shows each GPU with its PCI location and
  free memory, and lets an admin choose one or exclude some from the automatic choice. The CPU alone keeps up with a
  few cameras.
- **Language model:** optional. Point CamWall AI at an Ollama, LM Studio or vLLM server on the LAN and run its
  capability check. See [docs/ai.md](docs/ai.md) for measured models and how much GPU memory each needs.
- **NVRs and hubs with channels** (for example a Reolink Home Hub): CamWall adds each channel as its own camera. A
  hub added to an earlier 2.2 build as one camera shows **Split into channels** on its Edit page
  ([docs/cameras.md](docs/cameras.md)).
- **USB export without a USB drive:** add `"usbDrives": ["<folder>"]` to the NVR's `config.json` to use a folder.
- **Pairing without a screen** (Docker, a server): `CamWallNVR --pair-code` and `CamWallAI --pair-code` print the
  pairing code. See [Add-ons](docs/addons.md#pairing).
- Packaging (installers, .deb, Docker) is described in [Building from source](docs/building.md).

## Documentation

- [System requirements and permissions](docs/requirements.md): what CamWall needs and every privilege it uses
- Installing: [Windows](docs/install-windows.md) · [Linux](docs/install-linux.md) · [macOS](docs/install-macos.md) · [Docker](docs/install-docker.md)
- [Using CamWall on an AREDN mesh](docs/aredn.md): placement, bandwidth, advertised services, Part 97
- [Time and camera clocks](docs/time.md): clock sync, time server, offline time, the offset log
- [Add-ons: CamWall NVR and CamWall AI](docs/addons.md): pairing, permissions, recordings, relays, AI overlays
- [CamWall NVR](docs/nvr.md) and [CamWall AI](docs/ai.md): install, requirements, ports, permissions, GPU sizing
- [Search](docs/search.md): description, appearance and face search in recordings
- [Face watch](docs/face-watch.md): watching for a missing person with CamWall AI, its limits, and the legal notes
- [Configuration reference](docs/configuration.md)
- [Security](docs/security.md)
- [Troubleshooting](docs/troubleshooting.md)
- [Building from source](docs/building.md)
- [Changelog](CHANGELOG.md)

## License

CamWall is free software under the [GNU General Public License v3.0](LICENSE). You may use, study, share and
modify it; if you distribute modified versions, they must be under the same license with source available.

CamWall uses .NET (MIT license) and, optionally, [FFmpeg](https://ffmpeg.org/) (LGPL/GPL), which you install
separately.

### AI models in CamWall AI

CamWall AI ships or downloads pretrained models, each under its own licence (listed with checksums in
[src/CamWall.Ai/models/README.md](src/CamWall.Ai/models/README.md)). Two need a note:

- **Body pose (RTMPose-S, OpenMMLab MMPose):** the weights are Apache-2.0, but some of the seven datasets they were
  trained on have their own terms, partly non-commercial. CamWall uses them for public-safety volunteer work; check
  the dataset terms before any commercial use.
- **Person re-identification (Intel Open Model Zoo):** Intel publishes the model under Apache-2.0 but does not say
  what data it was trained on. CamWall relies on Intel's licence designation.

## Trademarks

Blue Iris, Windows, macOS, Docker, NVIDIA, Raspberry Pi, ONVIF, Reolink and any other product, company or
organization names mentioned here are trademarks or registered trademarks of their respective owners. CamWall is
an independent project and is not affiliated with or endorsed by any of them. The traffic camera images in the
screenshot are from Caltrans' public camera feeds.
