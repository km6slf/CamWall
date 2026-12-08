#!/bin/sh
# CamWall AI install for Linux distributions with systemd (Debian/Ubuntu users: prefer the .deb package).
# Run from the unpacked tarball as root:   sudo ./install.sh          Uninstall:  sudo ./install.sh --uninstall
# Files in /opt/camwall-ai, a "camwall-ai" system account, the systemd service, and a firewall rule for TCP 8090
# (ufw or firewalld, when one is active). The MemryX MX3 needs MemryX's own driver and runtime packages
# (memx-drivers, memx-accl, mxa-manager); CamWall AI uses ONNX Runtime when they are missing.
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run as root (sudo ./install.sh)"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)

firewall() { # open|close
  if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then
    if [ "$1" = open ]; then ufw allow 8090/tcp comment "CamWall AI" >/dev/null; else ufw delete allow 8090/tcp >/dev/null 2>&1 || true; fi
  elif command -v firewall-cmd >/dev/null && firewall-cmd --state >/dev/null 2>&1; then
    if [ "$1" = open ]; then firewall-cmd --permanent --add-port=8090/tcp >/dev/null; else firewall-cmd --permanent --remove-port=8090/tcp >/dev/null 2>&1 || true; fi
    firewall-cmd --reload >/dev/null
  fi
}

if [ "${1:-}" = "--uninstall" ]; then
  systemctl disable --now camwall-ai 2>/dev/null || true
  firewall close
  rm -rf /opt/camwall-ai /etc/systemd/system/camwall-ai.service
  systemctl daemon-reload
  echo "CamWall AI removed. Its data is still in /var/lib/camwall-ai (delete it, and the 'camwall-ai' user, if you don't need them)."
  exit 0
fi

command -v systemctl >/dev/null || { echo "This installer needs systemd."; exit 1; }
mkdir -p /opt/camwall-ai
cp -r "$here/app/." /opt/camwall-ai/
chmod 755 /opt/camwall-ai/CamWallAI
install -m 0644 "$here/camwall-ai.service" /etc/systemd/system/camwall-ai.service
if ! id camwall-ai >/dev/null 2>&1; then
  useradd --system --home-dir /var/lib/camwall-ai --no-create-home --shell /usr/sbin/nologin camwall-ai
fi
# hardware decoding and the MemryX module need the device groups (memx: the group of /dev/memx* when present)
for g in video render; do getent group "$g" >/dev/null && usermod -aG "$g" camwall-ai; done
for d in /dev/memx*; do [ -e "$d" ] && usermod -aG "$(stat -c %G "$d")" camwall-ai || true; done
firewall open

systemctl daemon-reload
systemctl enable --now camwall-ai
port=$(cat "/var/lib/camwall-ai/config.json" 2>/dev/null | tr -d ' \t\r\n' | grep -o '"port":[0-9]*' | head -1 | cut -d: -f2)
port=${port:-8090}
echo "CamWall AI is running on port $port. Pair it from CamWall: Settings > Add-ons."
echo "If another program holds port $port, CamWall AI uses the next free port 10 above it ($((port + 10)), $((port + 20))...); 'journalctl -u camwall-ai' shows which."
command -v ffmpeg >/dev/null || echo "Install ffmpeg 6 or later (e.g. 'apt install ffmpeg'): CamWall AI needs it to decode video."
