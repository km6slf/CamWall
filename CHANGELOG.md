# Changelog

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
