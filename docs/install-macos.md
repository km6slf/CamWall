# Installing on macOS

macOS 14 Sonoma or later, Apple silicon (`arm64`) or Intel (`x64`). See [requirements](requirements.md) for
everything the installer changes.

> **Status:** the Windows and Linux packages have been tested; the macOS build and installer scripts are provided but have **not yet been tested on a Mac**.
> Reports and fixes are welcome.

## Install

```sh
tar xzf camwall-<version>-macos-arm64.tar.gz          # Intel Macs: -macos-x64
cd camwall-<version>-macos-arm64
sudo ./install.sh                                      # sudo ./install.sh --uninstall to remove
brew install ffmpeg                                    # recommended: live video and snapshot stamps
```

If macOS says the download "can't be opened because Apple cannot check it for malicious software", the release
isn't notarized: remove the quarantine flag first with `xattr -dr com.apple.quarantine camwall-<version>-macos-arm64`.
The installer gives the program an ad-hoc signature, which Apple silicon requires.

CamWall then runs in the background (launchd, as the hidden `_camwall` account) and starts with the Mac.
Open http://localhost:8088/ and create the admin account in Settings > Users.

From a terminal (e.g. over SSH):

```sh
sudo -u _camwall /Library/CamWall/CamWall --home "/Library/Application Support/CamWall" --reset-admin admin
sudo launchctl kickstart -k system/org.camwall.camwall
```

## Network access

- The macOS **firewall** (System Settings > Network > Firewall) works per app. The installer allows CamWall; if
  you turn the firewall on later and CamWall is blocked, allow it there.
- **Local Network access**: macOS may ask whether CamWall may find devices on your local network. Allow it,
  or CamWall can't reach cameras. (System Settings > Privacy & Security > Local Network.)
- Who may connect, and the port, are set in **Settings > Network > Network access**. Port changes need
  **Restart CamWall**.

## GPU video encoding

Macs encode H.264 and H.265 in hardware (VideoToolbox). No Mac encodes AV1 in hardware yet, so AV1 uses the
software encoder (fine for a few streams); browsers that can't decode AV1 in hardware get H.265 or H.264 anyway.

## Building the .pkg installer

On a Mac with the .NET 10 SDK: `sh packaging/macos/build.sh` makes the tarballs and `CamWall-<version>-macos-<arch>.pkg`.
Signed and notarized builds need an Apple Developer ID; see the comments at the top of that script.
