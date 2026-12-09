# System requirements and permissions

This page lists what CamWall needs to run, and **every permission and system change it makes**, so you can decide
whether and where to install it.

## The CamWall computer (server)

| | Minimum | Recommended |
|---|---|---|
| **Windows** | Windows 10 version 1809 or Windows Server 2019, x64 | Windows 11 |
| **Linux** | x64 or ARM64 with systemd and glibc 2.31+ (Debian 11+, Ubuntu 20.04+, Raspberry Pi OS 64-bit, Fedora, RHEL 9) | Debian 12 / Ubuntu 24.04 |
| **macOS** | macOS 14 Sonoma, Apple silicon or Intel | current macOS |
| **CPU / RAM** | 2 cores, 1 GB RAM (snapshots and MJPEG only) | 4 cores, 4 GB RAM |
| **Disk** | 150 MB for the program, plus about 1 MB per camera | |
| **Network** | Reaches the cameras (LAN or mesh); viewers reach it on one TCP port (default 8088) | Wired connection |
| **Video (optional)** | [FFmpeg](https://ffmpeg.org/) 6 or newer | FFmpeg 8 with a hardware encoder (below) |

No separate .NET runtime is needed: releases are self-contained. 32-bit systems (Raspberry Pi OS 32-bit, ARMv7)
are not supported.

### Video encoding

Live video for "Live" cameras is converted by FFmpeg into what each viewer can decode. A **hardware video
encoder** makes this cheap; without one, software encoders work for a few cameras.

| Hardware | AV1 | H.265 | H.264 | Notes |
|---|---|---|---|---|
| NVIDIA GeForce RTX 40/50, RTX Ada/Blackwell | yes | yes | yes | Windows and Linux (NVIDIA driver; in Docker the NVIDIA Container Toolkit) |
| NVIDIA GTX 10/16, RTX 20/30 | no | yes | yes | |
| Intel Arc, Core Ultra (Meteor Lake and later) | yes | yes | yes | Windows (Quick Sync), Linux (VA-API) |
| Intel 7th-13th gen Core, N100/N150 | no | yes | yes | |
| AMD Radeon RX 7000 / Ryzen 7040 and later | yes | yes | yes | Windows (AMF), Linux (VA-API) |
| Apple silicon / Intel Macs | no | yes | yes | VideoToolbox |
| Raspberry Pi 5 | no | no | no | no hardware encoder: software only (fine for MJPEG/snapshots, a few video streams) |
| none | software | software | software | SVT-AV1 / x265 / x264, about 1 core per 720p stream; limited to 2 at once by default |

CamWall tests each encoder when it starts. The test measures speed (frames per second at 1080p) and how much delay
the encoder adds. The results are cached in `data/video-probe.json` until ffmpeg changes and are shown in Settings >
Network > Video encoding, which also has a **Test encoders again** button. CamWall encodes once per camera, codec
and tier, and every viewer of that camera shares the encode. It spreads encodes over the GPUs (for example NVENC
and Quick Sync) and falls back to the next encoder or codec when one is full. Consumer NVIDIA cards allow 8
simultaneous encodes (`maxHardwareEncodes`).

**AV1** gives the best picture for the bandwidth, which matters most on the mesh. To encode AV1 in hardware you need
an NVIDIA RTX 40 series or newer, an Intel Arc or Core Ultra, or an AMD RX 7000 / Ryzen 7040 or newer. Apple M3 and
later Macs decode AV1 but cannot encode it. With **Auto**, CamWall uses AV1 when this computer encodes it and the
viewer's browser decodes it in hardware. If AV1 adds more than 500 ms of delay over H.264 on this computer, CamWall
uses H.265 or H.264 instead (`av1ExtraLatencyLimitMs`). All encoders use low-latency settings.

**Tiers.** Viewers on the LAN get the camera's full size. Viewers on mesh addresses (`meshViewerRanges`, default
`10.0.0.0/8`, except addresses on this computer's own networks) get 640x360 at 15 fps. The bitrate depends on the
codec: about 350 kbit/s for AV1, 450 for H.265 and 600 for H.264. A mesh viewer can press **Full quality** in the
full-screen view to get the full size for that camera.

### CamWall AI: detection hardware

[CamWall AI](ai.md) detects people with a MemryX MX3 module first, then a GPU, then the CPU. The Windows build uses
any DirectX 12 GPU (NVIDIA, AMD, Intel) through DirectML, with no extra install. The Linux build uses the CPU unless
it is built for CUDA (NVIDIA, with CUDA 12 and cuDNN 9 installed). The macOS build uses CoreML. Its Hardware page
lists the GPUs it found and what it uses each for; see [GPUs](ai.md#gpus).

## Viewers (browsers)

Any current browser: Chrome, Edge, Firefox, Safari (macOS, iOS 17.1+, iPadOS), Android browsers. Nothing to
install. Video uses the browser's Media Source Extensions; a browser without them, or without hardware decoding
for any of AV1/H.265/H.264, gets JPEG pictures instead. Typical hardware decoding:

| Viewer device | Gets |
|---|---|
| Recent PCs/laptops (2021+ GPUs), Android phones with AV1 decoders, iPhone 15 Pro and later, M3 Macs and later | AV1 |
| Older Macs and iPhones, most Windows PCs with H.265 decoding | H.265 |
| Everything else | H.264 |

## Cameras

- **ONVIF** cameras (Profile S; most IP cameras made since about 2012): discovery, all streams, snapshots, PTZ.
- **MJPEG** cameras or apps (e.g. Android "IP Webcam"): live pictures.
- Anything with a **JPEG snapshot URL**.
- **RTSP-only** cameras (no ONVIF, no snapshot): wall pictures are taken from the video with ffmpeg
  ([docs/cameras.md](docs/cameras.md)).
- For video, the camera's **RTSP H.264/H.265** stream is used when ONVIF reports one (most efficient), otherwise
  its MJPEG stream.

## Permissions and system changes

CamWall runs as an **unprivileged account**. Administrator/root rights are used **only by the installer** and by
a small, separately installed **network helper** that can change one firewall rule. Nothing runs with admin
rights while you watch cameras.

### Windows (installer)

| Change | Why | Undo |
|---|---|---|
| Installs to `C:\Program Files\CamWall` | program files (normal users can read, not modify) | uninstaller |
| Windows service **CamWall**, account **`NT SERVICE\CamWall`** (a virtual account: no password, no rights beyond what is listed here), startup type **Manual** (Automatic, delayed, only if you tick "Start CamWall when Windows starts" or turn it on in Settings), restarts on failure | runs CamWall without anyone logged in | uninstaller |
| Data folder `C:\ProgramData\CamWall`, access limited to the service, SYSTEM and Administrators | accounts, cameras, encrypted camera passwords, logs | uninstaller asks whether to delete it |
| Windows Firewall rule **CamWall**: inbound TCP 8088, **only for `CamWall.exe`**, **Private and Domain** networks, from private address ranges (10.x, 172.16-31.x, 192.168.x, 100.64-127.x, IPv6 local) | lets LAN/mesh/VPN devices connect | uninstaller |
| Windows Firewall rule **CamWall (mDNS)**: inbound UDP 5353, only for `CamWall.exe`, the same network types, this network segment only (local subnet); present only while Settings > Network lets other devices connect | other devices resolve `camwall.local` | uninstaller |
| Scheduled task **CamWall Network Helper**: runs `tools\windows\NetworkHelper.ps1` as SYSTEM when CamWall asks; the service account may **start** it but not change it | lets an admin change the port, network types and address ranges in Settings without an admin prompt; the helper only ever edits the "CamWall" and "CamWall (mDNS)" rules and validates every value | uninstaller |
| Scheduled task **CamWall Startup Helper**: runs `tools\windows\StartupHelper.ps1` as SYSTEM when CamWall asks; the service account may **start** it but not change it | lets an admin turn "Start when this computer starts" on or off in Settings > Add-ons; the helper only switches the services CamWall, CamWallNVR and CamWallAi between Automatic (delayed) and Manual, and validates the request. (The service account itself gets no right to change a service: that right would let it run any program as SYSTEM.) | uninstaller |
| Only when **Time server** is turned on (Settings > Time): Windows Time's NTP server turned on (`NtpServer\Enabled=1`, `AnnounceFlags=5`) and firewall rule **CamWall time server** (inbound UDP 123 for the Windows Time service, same networks and ranges) | cameras set their clocks from this computer; Windows Time already owns port 123 | turning the option off, or the uninstaller, restores the previous Windows Time settings |
| Optional: FFmpeg via winget (`Gyan.FFmpeg`, machine-wide) | live video, snapshot stamps | Apps & Features |
| winget's ffmpeg package folder: **Users** given read and run (as Program Files normally has); a copy of `ffmpeg.exe` and `ffprobe.exe` in `C:\Program Files\CamWall ffmpeg` (also made by the NVR and AI installers) | winget leaves ffmpeg readable only by the installing user, so the service accounts couldn't run it | the copy: uninstalling the last CamWall program |
| Start menu / desktop shortcuts | open http://localhost:8088/ | uninstaller |

Portable zip: no installer, no service, no helper. CamWall runs as you. The first time it listens on the
network, Windows asks whether to allow it on private networks (answer "Allow"). Settings > Network can show an
admin prompt to update the firewall rule.

### Linux (.deb or install.sh)

| Change | Why | Undo |
|---|---|---|
| Files in `/opt/camwall`, link `/usr/bin/camwall` | program | `apt remove camwall` / `install.sh --uninstall` |
| System account **`camwall`** (no login, no password), added to `video` and `render` groups if they exist | runs the service; the groups allow GPU video encoding | `apt purge camwall` |
| systemd service **camwall** (`/lib/systemd/system/camwall.service`) with `CAP_NET_BIND_SERVICE` (to allow ports below 1024 such as 80, and UDP 123 for the time server) and `ProtectSystem=full`, `ProtectHome=true`, `PrivateTmp=true`; started at install but **not enabled** (it doesn't start at boot unless you turn that on in Settings > Add-ons or run `sudo systemctl enable camwall`; an upgrade keeps your choice) | runs CamWall, restarts it | as above |
| Data in `/var/lib/camwall` (mode 750, owned by `camwall`; key files mode 600) | settings, cameras, logs | `apt purge camwall` |
| **Network helper** `/usr/lib/camwall/network-helper` (root, mode 755) and **a sudoers file** `/etc/sudoers.d/camwall` that lets `camwall` run exactly `network-helper status` and `network-helper apply /var/lib/camwall/data/network-request.txt`, `systemctl start camwall-nvr.service` / `camwall-ai.service` (Start add-ons with CamWall), and `systemctl enable` / `disable` for `camwall.service`, `camwall-nvr.service` and `camwall-ai.service` (Start when this computer starts), nothing else | lets Settings > Network open CamWall's port in **ufw** or **firewalld** (only from the allowed address ranges), plus UDP 123 when the time server is on; it touches only rules tagged "camwall" and validates every value | `apt remove camwall` |
| Menu entry `/usr/share/applications/camwall.desktop` | opens the wall in a browser | as above |

The service does not use `NoNewPrivileges=true`, because the helper is started through sudo; it is otherwise
sandboxed as listed. If no ufw/firewalld is active, nothing is changed. If you manage nftables/iptables
directly, open the port yourself.

### macOS (install.sh / .pkg)

| Change | Why | Undo |
|---|---|---|
| Files in `/Library/CamWall` | program | `sudo ./install.sh --uninstall` |
| Hidden system account **`_camwall`** (UID below 500, no shell) | runs the service | `sudo dscl . -delete /Users/_camwall` |
| launchd daemon `/Library/LaunchDaemons/org.camwall.camwall.plist` (KeepAlive) | runs CamWall at boot, restarts it | uninstall |
| Data in `/Library/Application Support/CamWall` (mode 750, owned by `_camwall`) | settings, cameras, logs | delete the folder |
| Application firewall: CamWall added and allowed (`socketfilterfw --add/--unblockapp`) | when the macOS firewall is on, lets CamWall accept connections | uninstall |
| Ad-hoc code signature (unsigned builds only) | Apple silicon refuses unsigned programs | - |

The macOS firewall works per app, not per port, so "who may connect" is enforced by CamWall itself. macOS may
ask for **Local Network** access the first time CamWall contacts cameras; allow it, or cameras stay unreachable.

### Docker

The container runs CamWall as an unprivileged `camwall` user. The program file has the `cap_net_bind_service`
file capability, so the optional time server can use UDP 123 without root. **Host networking** is recommended so CamWall can
discover cameras (multicast) and announce `camwall.local`; this gives the container the host's network view, not
extra privileges. GPU encoding needs `/dev/dri` plus the host's `render` and `video` group IDs (`--group-add`) on Intel/AMD, or the
NVIDIA Container Toolkit ([details](install-docker.md#video-encoding)). No firewall changes
are made from inside the container: open the port on the host.

## Ports and network traffic

| Direction | Port | Purpose |
|---|---|---|
| Inbound | TCP 8088 (configurable) | web interface, video and pictures for viewers |
| Inbound/outbound | UDP 5353 multicast (local network only) | `camwall.local` name (mDNS/Bonjour); can be turned off |
| Outbound | cameras' HTTP/HTTPS (80/443/8000/8080...), RTSP (554), ONVIF | pictures, video, PTZ |
| Outbound | UDP 3702 multicast | ONVIF camera discovery during a network scan |
| Outbound | the AREDN node's web port (80/8080) | mesh host list, AREDN setup assistant |
| Inbound | UDP 123, only when **Time server** is on | cameras set their clocks from CamWall ([time](time.md)) |
| Outbound | the add-ons' web ports | signed calls to paired [CamWall NVR / CamWall AI](addons.md) (health every 60 s, relays, detections) |
| Inbound | TCP 8088 (same port) | signed calls from paired add-ons (`/api/svc/...`) and camera relays (`/api/relay/...`) |
| Inbound/outbound | UDP 5353 multicast | finding add-ons (**Find add-ons on this network**, only when clicked) |
| Outbound | UDP 123 to `pool.ntp.org` / `time.cloudflare.com`, every 30 minutes, only when **Check this computer's clock against internet time** is on (off by default) | internet time check |

CamWall never contacts the internet: no telemetry, no update checks, no cloud services. The one exception is
the internet time check, which is off unless you turn it on (a standard time request that carries no
information about you or your cameras).
