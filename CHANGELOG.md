# Changelog

## 2.1.0

Camera clocks and time ([docs/time.md](docs/time.md)).

- **Clock check**: every camera's clock is read every 10 minutes and after it comes back online (ONVIF; Hikvision
  and Dahua HTTP APIs for cameras without ONVIF; RTCP sender reports as a read-only fallback). Settings > Cameras
  has a **Clock** column ("45 d behind"), **Check clocks** and **Sync clocks**, and a **Sync** button per camera.
- **Automatic sync**: cameras more than 2 seconds off are set to CamWall's time (UTC, keeping their time zone).
  On by default; each camera can opt out.
- **CamWall's own time**: the operating system's sync status, or optionally internet time (off by default;
  corrects a wrong computer clock without changing it); offline, admins confirm it ("Is this time correct?") or take it from
  their phone. Cameras are only set from a trusted time.
- **Time server** (optional): SNTP on UDP 123 on Linux, macOS and Docker; on Windows the network helper turns on
  Windows Time's server. Synced ONVIF cameras are pointed at it. The network helpers open UDP 123 when it's on.
- **Offset log** `data/clock-offsets.jsonl`: every reading, sync and clock jump, for correcting recordings later.
  Settings > Time lists recent changes.
- **Hide the camera's date overlay** (ONVIF) for clocks that can't be fixed; **enter a reading by hand** for
  cameras that can't be read.
- **Fix**: cameras with clocks far off can now be added and controlled. ONVIF logins are stamped with the camera's
  own time; many cameras rejected CamWall's logins before.
- Docker images give CamWall the `cap_net_bind_service` capability for the time server.

## 2.0.0

First public release.

- Runs on **Windows, Linux (x64/ARM64) and macOS** (.NET 10), as a service, a portable copy, or in Docker.
  Installers: Windows Setup.exe, Debian/Ubuntu .deb, tarballs with install scripts.
- **Settings page**: cameras, find cameras (inspect an address, scan a network range with ONVIF discovery, add by
  snapshot or MJPEG URL), camera logins, user accounts (admin/viewer), network options.
- **Streams**: duplicate camera profiles merged, labelled Main/Sub/Third by resolution with the camera's own
  names; separate wall and full-screen streams; "Re-check streams".
- **Speed per camera**: Mesh-friendly, Fast, Live (MJPEG).
- **Video**: AV1, H.265 or H.264 per viewer, chosen from what the viewer's hardware decodes, encoded with
  NVIDIA/Intel/AMD/Apple/VA-API hardware or software; one shared encode per camera/size/codec.
- **Push feed**: one connection per browser carries all pictures and video.
- **Camera links** (`/?cam=<id>`), **Save snapshot** with name/time stamp.
- **Network access**: allowed networks, port, OS firewall rule via a least-privilege helper; secure default
  (only the CamWall computer until an admin exists; private ranges only).
- **AREDN setup assistant**, support for the newer node API (`/a/sysinfo`), `camwall.local` via mDNS.
- `--reset-admin` for computers without a screen or a forgotten password.

## 1.x

PowerShell/.NET Framework version for Windows only, used on a RACES group's AREDN camera network.
