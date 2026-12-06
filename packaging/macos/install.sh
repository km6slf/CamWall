#!/bin/sh
# CamWall install for macOS (Apple silicon or Intel). Used by the .pkg (as its postinstall) and by the tarball:
#   sudo ./install.sh            Uninstall:   sudo ./install.sh --uninstall
# Installs to /Library/CamWall, data in "/Library/Application Support/CamWall", runs as the hidden account
# "_camwall" through launchd, and allows CamWall through the macOS application firewall.
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
plist=/Library/LaunchDaemons/org.camwall.camwall.plist
data="/Library/Application Support/CamWall"
fw=/usr/libexec/ApplicationFirewall/socketfilterfw

if [ "${1:-}" = "--uninstall" ]; then
  launchctl bootout system "$plist" 2>/dev/null || true
  rm -f "$plist"
  "$fw" --remove /Library/CamWall/CamWall >/dev/null 2>&1 || true
  rm -rf /Library/CamWall
  echo "CamWall removed. Its data is still in \"$data\" (delete it, and the _camwall account with 'sudo dscl . -delete /Users/_camwall', if not needed)."
  exit 0
fi

# Files (the .pkg has already put them in place; the tarball copies them now)
if [ -d "$here/app" ]; then mkdir -p /Library/CamWall && cp -R "$here/app/." /Library/CamWall/; fi
chmod 755 /Library/CamWall/CamWall
# Apple silicon refuses unsigned programs: give it an ad-hoc signature if it has none (release builds are signed).
codesign -v /Library/CamWall/CamWall 2>/dev/null || codesign --force --sign - /Library/CamWall/CamWall

# Hidden service account (UID below 500 so it doesn't show at login)
if ! dscl . -read /Users/_camwall >/dev/null 2>&1; then
  uid=399; while dscl . -list /Users UniqueID | awk '{print $2}' | grep -qx "$uid" || dscl . -list /Groups PrimaryGroupID | awk '{print $2}' | grep -qx "$uid"; do uid=$((uid - 1)); done
  dscl . -create /Groups/_camwall PrimaryGroupID "$uid"
  dscl . -create /Users/_camwall UniqueID "$uid"
  dscl . -create /Users/_camwall PrimaryGroupID "$uid"
  dscl . -create /Users/_camwall UserShell /usr/bin/false
  dscl . -create /Users/_camwall NFSHomeDirectory "$data"
  dscl . -create /Users/_camwall RealName "CamWall service"
  dscl . -create /Users/_camwall IsHidden 1
fi
mkdir -p "$data"
chown -R _camwall:_camwall "$data"
chmod 750 "$data"

# Application firewall: allow CamWall to accept connections (only matters when the firewall is on)
"$fw" --add /Library/CamWall/CamWall >/dev/null 2>&1 || true
"$fw" --unblockapp /Library/CamWall/CamWall >/dev/null 2>&1 || true

# Service
[ -f "$here/org.camwall.camwall.plist" ] && cp "$here/org.camwall.camwall.plist" "$plist"
chown root:wheel "$plist"; chmod 644 "$plist"
launchctl bootout system "$plist" 2>/dev/null || true
launchctl bootstrap system "$plist"
echo "CamWall is running: open http://localhost:8088/ on this Mac to create the admin account."
command -v ffmpeg >/dev/null || [ -x /opt/homebrew/bin/ffmpeg ] || echo "Tip: 'brew install ffmpeg' enables live video and snapshot stamps."
