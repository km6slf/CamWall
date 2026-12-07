# CamWall NVR

CamWall NVR is the recording add-on for CamWall 2.2. It records the cameras CamWall tells it to record and keeps
the footage on its own disk. It plays recordings back on a timeline, exports clips, and runs deployments (plan,
run, close-out with an evidence package). While it is paired, it also keeps the camera clocks.

You manage cameras and users in CamWall. The NVR gets the camera list and a copy of the accounts from CamWall. See
[Add-ons](addons.md) for pairing, permissions and what CamWall shares.

## Install

| System | Package | Runs as |
|---|---|---|
| Windows 10/11 x64 | `CamWallNVR-<v>-windows-x64-setup.exe` | service `CamWallNVR`, virtual account `NT SERVICE\CamWallNvr` |
| Debian/Ubuntu (amd64, arm64) | `camwall-nvr_<v>_<arch>.deb` | systemd unit `camwall-nvr`, user `camwall-nvr` |
| Other Linux | `camwall-nvr-<v>-linux-<arch>.tar.gz`, then `sudo ./install.sh` | the same |
| macOS | `camwall-nvr-<v>-macos-<arch>.tar.gz`, then `sudo ./install.sh` | launchd daemon, hidden user `_camwallnvr` |
| Docker | `packaging/docker/docker-compose.nvr.yml` | container `camwall-nvr`, host networking |

After installing, open `http://localhost:8089/` on the NVR computer. It shows a pairing code. In CamWall, open
**Settings > Add-ons**, find the NVR (or type its address) and enter the code. Then turn on **Record with NVR**
for each camera in CamWall.

Data lives in `%ProgramData%\CamWallNVR` (Windows), `/var/lib/camwall-nvr` (Linux) or
`/Library/Application Support/CamWallNVR` (macOS). Recordings go to `recordings/` there unless `config.json` sets
`"recordings"` to another folder. On Linux and macOS, give the service user (`camwall-nvr`, `_camwallnvr`) write
access to that folder.

## Requirements

- **ffmpeg 6 or later.** The Windows installer can install it with winget. The .deb recommends the `ffmpeg`
  package. On other systems, install it yourself or set `"ffmpeg"` in `config.json`. The NVR also looks for an
  `ffmpeg` next to its program.
- **A video encoder.** The NVR always compresses. At startup it tests every encoder (a short 1080p30 encode) and
  shows the result on its Status page. Its order of preference:
  1. AV1 in hardware: NVIDIA RTX 40 series or later (`av1_nvenc`), Intel Arc or Core Ultra (`av1_qsv`), AMD
     RX 7000 or Ryzen 7040 or later (`av1_amf`), or VA-API on Linux (`av1_vaapi`).
  2. H.265, then H.264, in hardware.
  3. SVT-AV1 in software (`libsvtav1`), only while the CPU test says it keeps up.
  4. Copy without re-encoding. The NVR re-encodes these segments to AV1 later, in the background.

  Consumer NVIDIA cards allow about 8 encoder sessions at once. The NVR spreads cameras across the encoders it
  has (`encoderSessions` in `config.json`).
- **Disk.** At `Normal` quality, AV1 is capped at 300 kbit/s for a sub stream (about 3.2 GB a day) and 1.3 Mbit/s
  for a 1080p main stream (about 14 GB a day). H.265 takes 1.4 times that and H.264 twice that. `Low` is 0.6
  times and `High` 1.8 times. Retention (days, size and a free-space guard) is in `config.json` under
  `"retention"`.

## Network and ports

| Direction | Port | What for |
|---|---|---|
| Inbound | TCP 8089 | web pages, CamWall's service calls, relays, playback (`"port"` in `config.json`) |
| Inbound/outbound | UDP 5353 multicast (this network segment only) | mDNS: announces `_camwall-nvr._tcp` so CamWall's **Find add-ons on this network** sees it. `"mdns": false` turns it off |
| Outbound | the cameras' RTSP (usually TCP 554) and ONVIF (usually TCP 80) | recording and camera clocks |
| Outbound | CamWall's port (8088) and CamWall AI's (8090) | signed service calls |

The Windows installer adds two firewall rules for `CamWallNVR.exe`: TCP 8089 from private address ranges, and UDP
5353 from the local subnet. Both apply on private and domain networks only. Uninstalling removes them.

## Permissions

- The service runs under its own account (above), never as an administrator or root. Its data folder is readable
  only by that account, SYSTEM/root and administrators. The folder holds the pairing secrets, the encrypted account
  copy and the footage.
- On Linux the account is added to the `video` and `render` groups for VA-API, Quick Sync and NVENC.
- Signing in: from a CamWall **Recordings** link (a signed 5-minute link that works once), or directly with a
  CamWall user name and password. The NVR checks those against its copy of CamWall's accounts. Users need the
  *view recordings* permission. *export clips* and *manage deployments* unlock exports and deployments. Admins
  have them all.

## What crosses an RF link

When CamWall and the NVR are on different sites joined by an AREDN link, these cross the link:

- Signed service calls: the camera list (without camera logins, unless an admin allows it for this NVR), events,
  clock readings, and the relay list. These are small JSON messages, every 60 seconds or on change.
- Live video only for cameras set to **Live video through the NVR**. The NVR's relay crosses once, and CamWall
  shares it with every viewer.
- Playback and exports, only while someone watches or downloads them.
- Not the account copy. CamWall sends accounts only on a local LAN, so on a routed link, sign in to the NVR from
  CamWall's **Recordings** link.

Recording itself stays local. The NVR should sit on the same LAN as the cameras it records, so camera streams
never cross the RF link.

## Configuration

`config.json` in the data folder (see `packaging/nvr.config.example.json`):

| Key | Default | Meaning |
|---|---|---|
| `port` | 8089 | web port |
| `viewerUrl` | none | the address browsers use for this NVR, if it differs from what CamWall uses |
| `recordings` | `<data>/recordings` | where footage goes |
| `segmentSeconds` | 10 | length of a recording segment |
| `encoder` | `auto` | force one encoder (`av1_nvenc`, `libsvtav1`, `copy`, ...) |
| `quality` | `Normal` | `Low`, `Normal` or `High` |
| `encoderSessions` | per family | session limits per encoder family |
| `motion` / `motionFraction` | `auto` / 0.02 | motion marks on the timeline |
| `clockSync` | true | set camera clocks that are more than 2 s off |
| `clockKeeper` | false | keep camera clocks even while not paired |
| `retention` | 30 days | `days`, `maxGb`, `eventDays`, `diskGuardPercent` |
| `mdns` / `mdnsName` | true / host name | mDNS announcement and its name |
| `meshNetworks` | `10.0.0.0/8` | addresses treated as mesh (RF) rather than LAN |

## Development

`CAMWALL_NVR_DEVCAMS=<path to a JSON camera list>` runs the NVR without CamWall. It records the cameras in that
file and treats every request from this computer (loopback) as an admin.

> **Never set `CAMWALL_NVR_DEVCAMS` on a real install.** It bypasses sign-in for anyone on the NVR computer and
> ignores CamWall's camera list.

To run several installs on one computer, give each its own home and port:
`CamWallNVR --home <folder>`, with `"port"` in that folder's `config.json`.
