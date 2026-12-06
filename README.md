# CamWall

**A web camera wall with PTZ control for IP cameras on home networks and AREDN meshes.**

CamWall runs on one computer and shows all your IP cameras on a web page that any browser (PC, Mac, phone,
tablet) can open. It was built for amateur-radio emergency communications groups that put cameras on
[AREDN](https://www.arednmesh.org/) mesh networks, where bandwidth is scarce, and works just as well on an
ordinary LAN.

- **Finds cameras for you**: on an AREDN mesh it watches the node's host list and adds every camera it can log
  into; on any network it can inspect an address or scan a range (like Blue Iris's "find/inspect").
- **Any camera with a picture**: ONVIF cameras (most IP cameras), MJPEG streams, or any snapshot URL.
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
- **AREDN setup assistant** that checks your node and tells you exactly what to enter for mesh users to reach it,
  and a `camwall.local` name for the LAN.

Runs on **Windows 10/11, Linux (x64 and ARM64, including Raspberry Pi) and macOS**, or in **Docker**.

## Quick start

| System | Download | Install |
|---|---|---|
| Windows 10/11 (x64) | `CamWall-<version>-windows-x64-setup.exe` | Run it ([details](docs/install-windows.md)) |
| Windows, no install | `CamWall-<version>-windows-x64-portable.zip` | Unzip, run `CamWall.cmd` |
| Debian, Ubuntu, Raspberry Pi OS (64-bit) | `camwall_<version>_amd64.deb` / `_arm64.deb` | `sudo apt install ./camwall_*.deb` ([details](docs/install-linux.md)) |
| Other Linux with systemd | `camwall-<version>-linux-<arch>.tar.gz` | `sudo ./install.sh` |
| macOS 14+ (Apple silicon / Intel) | `camwall-<version>-macos-<arch>.tar.gz` | `sudo ./install.sh` ([details](docs/install-macos.md)) |
| Docker | build from this repo | [docs/install-docker.md](docs/install-docker.md) |

Then open **http://localhost:8088/** on that computer, create the admin account (Settings > Users), and add
cameras (Settings > Find cameras). On a computer without a screen, create the admin from a terminal:
`camwall --reset-admin <name>`.

For live video, install **ffmpeg** (the Windows installer offers to; `apt install ffmpeg`; `brew install ffmpeg`).
Without it CamWall still works, with pictures instead of video.

## Documentation

- [System requirements and permissions](docs/requirements.md): what CamWall needs and every privilege it uses
- Installing: [Windows](docs/install-windows.md) · [Linux](docs/install-linux.md) · [macOS](docs/install-macos.md) · [Docker](docs/install-docker.md)
- [Using CamWall on an AREDN mesh](docs/aredn.md): placement, bandwidth, advertised services, Part 97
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
