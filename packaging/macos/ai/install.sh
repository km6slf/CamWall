#!/bin/sh
# CamWall AI install for macOS (Apple silicon or Intel), from the unpacked tarball:
#   sudo ./install.sh            Uninstall:   sudo ./install.sh --uninstall
# Installs to /Library/CamWallAI, data in "/Library/Application Support/CamWallAI", runs as the hidden account
# "_camwallai" through launchd, and allows CamWall AI through the macOS application firewall. On a Mac detection
# runs on ONNX Runtime (there is no MemryX runtime for macOS).
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
plist=/Library/LaunchDaemons/org.camwall.ai.plist
data="/Library/Application Support/CamWallAI"
fw=/usr/libexec/ApplicationFirewall/socketfilterfw

if [ "${1:-}" = "--uninstall" ]; then
  launchctl bootout system "$plist" 2>/dev/null || true
  rm -f "$plist"
  "$fw" --remove /Library/CamWallAI/CamWallAI >/dev/null 2>&1 || true
  rm -rf /Library/CamWallAI
  echo "CamWall AI removed. Its data is still in \"$data\" (delete it, and the _camwallai account with 'sudo dscl . -delete /Users/_camwallai', if not needed)."
  exit 0
fi

# Files
mkdir -p /Library/CamWallAI && cp -R "$here/app/." /Library/CamWallAI/
chmod 755 /Library/CamWallAI/CamWallAI
# Apple silicon refuses unsigned programs: give it an ad-hoc signature if it has none (release builds are signed).
codesign -v /Library/CamWallAI/CamWallAI 2>/dev/null || codesign --force --sign - /Library/CamWallAI/CamWallAI

# Hidden service account (UID below 500 so it doesn't show at login)
if ! dscl . -read /Users/_camwallai >/dev/null 2>&1; then
  uid=399; while dscl . -list /Users UniqueID | awk '{print $2}' | grep -qx "$uid" || dscl . -list /Groups PrimaryGroupID | awk '{print $2}' | grep -qx "$uid"; do uid=$((uid - 1)); done
  dscl . -create /Groups/_camwallai PrimaryGroupID "$uid"
  dscl . -create /Users/_camwallai UniqueID "$uid"
  dscl . -create /Users/_camwallai PrimaryGroupID "$uid"
  dscl . -create /Users/_camwallai UserShell /usr/bin/false
  dscl . -create /Users/_camwallai NFSHomeDirectory "$data"
  dscl . -create /Users/_camwallai RealName "CamWall AI service"
  dscl . -create /Users/_camwallai IsHidden 1
fi
mkdir -p "$data"
chown -R _camwallai:_camwallai "$data"
chmod 750 "$data"

# Application firewall: allow CamWall AI to accept connections (only matters when the firewall is on)
"$fw" --add /Library/CamWallAI/CamWallAI >/dev/null 2>&1 || true
"$fw" --unblockapp /Library/CamWallAI/CamWallAI >/dev/null 2>&1 || true

# Service
cp "$here/org.camwall.ai.plist" "$plist"
chown root:wheel "$plist"; chmod 644 "$plist"
launchctl bootout system "$plist" 2>/dev/null || true
launchctl bootstrap system "$plist"
echo "CamWall AI is running on port 8090. Pair it from CamWall: Settings > Add-ons."
command -v ffmpeg >/dev/null || [ -x /opt/homebrew/bin/ffmpeg ] || echo "Install ffmpeg 6 or later ('brew install ffmpeg'): CamWall AI needs it to decode video."
