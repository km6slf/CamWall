#!/bin/sh
# CamWall NVR install for macOS (Apple silicon or Intel), from the unpacked tarball:
#   sudo ./install.sh            Uninstall:   sudo ./install.sh --uninstall
# Installs to /Library/CamWallNVR, data and recordings in "/Library/Application Support/CamWallNVR", runs as the
# hidden account "_camwallnvr" through launchd, and allows CamWall NVR through the macOS application firewall.
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
plist=/Library/LaunchDaemons/org.camwall.nvr.plist
data="/Library/Application Support/CamWallNVR"
fw=/usr/libexec/ApplicationFirewall/socketfilterfw

if [ "${1:-}" = "--uninstall" ]; then
  launchctl bootout system "$plist" 2>/dev/null || true
  rm -f "$plist"
  "$fw" --remove /Library/CamWallNVR/CamWallNVR >/dev/null 2>&1 || true
  rm -rf /Library/CamWallNVR
  echo "CamWall NVR removed. Its data and recordings are still in \"$data\" (delete them, and the _camwallnvr account with 'sudo dscl . -delete /Users/_camwallnvr', if not needed)."
  exit 0
fi

# Files
mkdir -p /Library/CamWallNVR && cp -R "$here/app/." /Library/CamWallNVR/
chmod 755 /Library/CamWallNVR/CamWallNVR
# Apple silicon refuses unsigned programs: give it an ad-hoc signature if it has none (release builds are signed).
codesign -v /Library/CamWallNVR/CamWallNVR 2>/dev/null || codesign --force --sign - /Library/CamWallNVR/CamWallNVR

# Hidden service account (UID below 500 so it doesn't show at login)
if ! dscl . -read /Users/_camwallnvr >/dev/null 2>&1; then
  uid=399; while dscl . -list /Users UniqueID | awk '{print $2}' | grep -qx "$uid" || dscl . -list /Groups PrimaryGroupID | awk '{print $2}' | grep -qx "$uid"; do uid=$((uid - 1)); done
  dscl . -create /Groups/_camwallnvr PrimaryGroupID "$uid"
  dscl . -create /Users/_camwallnvr UniqueID "$uid"
  dscl . -create /Users/_camwallnvr PrimaryGroupID "$uid"
  dscl . -create /Users/_camwallnvr UserShell /usr/bin/false
  dscl . -create /Users/_camwallnvr NFSHomeDirectory "$data"
  dscl . -create /Users/_camwallnvr RealName "CamWall NVR service"
  dscl . -create /Users/_camwallnvr IsHidden 1
fi
mkdir -p "$data"
[ -f "$data/config.json" ] || cp /Library/CamWallNVR/config.example.json "$data/config.json"
chown _camwallnvr:_camwallnvr "$data" "$data/config.json"
chmod 750 "$data"

# Application firewall: allow the NVR to accept connections (only matters when the firewall is on)
"$fw" --add /Library/CamWallNVR/CamWallNVR >/dev/null 2>&1 || true
"$fw" --unblockapp /Library/CamWallNVR/CamWallNVR >/dev/null 2>&1 || true

# Service
cp "$here/org.camwall.nvr.plist" "$plist"
chown root:wheel "$plist"; chmod 644 "$plist"
launchctl bootout system "$plist" 2>/dev/null || true
launchctl bootstrap system "$plist"
echo "CamWall NVR is running on port 8089. Open http://localhost:8089/ on this Mac for the pairing code."
command -v ffmpeg >/dev/null || [ -x /opt/homebrew/bin/ffmpeg ] || echo "Install ffmpeg 5.1 or later ('brew install ffmpeg'): the NVR can't record without it."
