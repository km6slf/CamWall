#!/bin/sh
# CamWall install for Linux distributions with systemd (Debian/Ubuntu users: prefer the .deb package).
# Run from the unpacked tarball as root:   sudo ./install.sh          Uninstall:  sudo ./install.sh --uninstall
# Does what the .deb does: files in /opt/camwall, a "camwall" system account, the systemd service, the firewall
# helper with its sudoers rule, and a menu entry.
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run as root (sudo ./install.sh)"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)

if [ "${1:-}" = "--uninstall" ]; then
  systemctl disable --now camwall 2>/dev/null || true
  [ -x /usr/lib/camwall/network-helper ] && /usr/lib/camwall/network-helper remove || true
  rm -rf /opt/camwall /usr/lib/camwall /etc/sudoers.d/camwall /etc/systemd/system/camwall.service /usr/share/applications/camwall.desktop /usr/local/bin/camwall
  systemctl daemon-reload
  echo "CamWall removed. Its data is still in /var/lib/camwall (delete it, and the 'camwall' user, if you don't need them)."
  exit 0
fi

command -v systemctl >/dev/null || { echo "This installer needs systemd."; exit 1; }
mkdir -p /opt/camwall /usr/lib/camwall
cp -r "$here/app/." /opt/camwall/
chmod 755 /opt/camwall/CamWall
install -m 0755 -o root -g root "$here/network-helper" /usr/lib/camwall/network-helper
install -m 0440 -o root -g root "$here/sudoers" /etc/sudoers.d/camwall
visudo -cf /etc/sudoers.d/camwall >/dev/null || { rm -f /etc/sudoers.d/camwall; echo "sudoers rule rejected; network settings will need manual firewall changes"; }
install -m 0644 "$here/camwall.service" /etc/systemd/system/camwall.service
[ -d /usr/share/applications ] && install -m 0644 "$here/camwall.desktop" /usr/share/applications/camwall.desktop
ln -sf /opt/camwall/CamWall /usr/local/bin/camwall

if ! id camwall >/dev/null 2>&1; then
  useradd --system --home-dir /var/lib/camwall --no-create-home --shell /usr/sbin/nologin camwall
fi
# GPU video encoding (VA-API / NVENC) needs the device groups
for g in video render; do getent group "$g" >/dev/null && usermod -aG "$g" camwall; done

stamp=$(mktemp)
systemctl daemon-reload
# started now, but not enabled: starting with the computer is off by default (running this again keeps an enabled unit
# enabled)
systemctl restart camwall
systemctl is-enabled --quiet camwall 2>/dev/null || echo "CamWall doesn't start when this computer starts. To have it start: CamWall Settings > Add-ons, or 'sudo systemctl enable camwall'."
# The web port: Settings > Network (data/settings.json), else config.json, else 8088
port=$(cat "/var/lib/camwall/data/settings.json" 2>/dev/null | tr -d ' \t\r\n' | grep -o '"network":{[^}]*' | grep -o '"port":[0-9]*' | head -1 | cut -d: -f2)
[ -n "$port" ] || port=$(cat "/var/lib/camwall/config.json" 2>/dev/null | tr -d ' \t\r\n' | grep -o '"port":[0-9]*' | head -1 | cut -d: -f2)
port=${port:-8088}
# the port it really runs on (another program may hold the configured one): data/ports.json, newest first, written at start
ports=/var/lib/camwall/data/ports.json
run=""
i=0
while [ $i -lt 10 ]; do
  if [ -f "$ports" ] && [ "$ports" -nt "$stamp" ]; then run=$(tr -d ' \t\r\n' < "$ports" | grep -o '"ports":\[[0-9]*' | grep -o '[0-9]*$'); break; fi
  i=$((i + 1)); sleep 1
done
rm -f "$stamp"
# the admin step, only while there is no account yet
admin=" to create the admin account"
tr -d ' \t\r\n' < /var/lib/camwall/data/settings.json 2>/dev/null | grep -q '"users":\[{' && admin=""
if [ -n "$run" ] && [ "$run" != "$port" ]; then
  echo "CamWall is running on port $run: port $port is taken (by another program or another CamWall). Open http://localhost:$run/ on this computer$admin."
elif [ -n "$run" ]; then
  echo "CamWall is running on port $run. Open http://localhost:$run/ on this computer$admin."
else
  echo "CamWall is set to port $port; if another program holds it, it uses the next free port 10 above ($((port + 10)), $((port + 20)), ...); 'journalctl -u camwall' shows which."
  echo "Open http://localhost:$port/ (or that next port) on this computer$admin."
fi
command -v ffmpeg >/dev/null || echo "Tip: install ffmpeg (e.g. 'apt install ffmpeg' or 'dnf install ffmpeg') for live video and snapshot stamps."
