#!/bin/sh
# CamWall NVR install for Linux distributions with systemd (Debian/Ubuntu users: prefer the .deb package).
# Run from the unpacked tarball as root:   sudo ./install.sh          Uninstall:  sudo ./install.sh --uninstall
# Files in /opt/camwall-nvr, a "camwall-nvr" system account, data and recordings in /var/lib/camwall-nvr, the
# systemd service, and a firewall rule for TCP 8089 (ufw or firewalld, when one is active).
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run as root (sudo ./install.sh)"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)

firewall() { # open|close
  if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then
    if [ "$1" = open ]; then ufw allow 8089/tcp comment "CamWall NVR" >/dev/null; else ufw delete allow 8089/tcp >/dev/null 2>&1 || true; fi
  elif command -v firewall-cmd >/dev/null && firewall-cmd --state >/dev/null 2>&1; then
    if [ "$1" = open ]; then firewall-cmd --permanent --add-port=8089/tcp >/dev/null; else firewall-cmd --permanent --remove-port=8089/tcp >/dev/null 2>&1 || true; fi
    firewall-cmd --reload >/dev/null
  fi
}

if [ "${1:-}" = "--uninstall" ]; then
  systemctl disable --now camwall-nvr 2>/dev/null || true
  firewall close
  rm -rf /opt/camwall-nvr /etc/systemd/system/camwall-nvr.service
  systemctl daemon-reload
  echo "CamWall NVR removed. Its data and recordings are still in /var/lib/camwall-nvr (delete them, and the 'camwall-nvr' user, if you don't need them)."
  exit 0
fi

command -v systemctl >/dev/null || { echo "This installer needs systemd."; exit 1; }
mkdir -p /opt/camwall-nvr
cp -r "$here/app/." /opt/camwall-nvr/
chmod 755 /opt/camwall-nvr/CamWallNVR
install -m 0644 "$here/camwall-nvr.service" /etc/systemd/system/camwall-nvr.service
if ! id camwall-nvr >/dev/null 2>&1; then
  useradd --system --home-dir /var/lib/camwall-nvr --no-create-home --shell /usr/sbin/nologin camwall-nvr
fi
# hardware video encoding (VA-API / QSV / NVENC) needs the device groups
for g in video render; do getent group "$g" >/dev/null && usermod -aG "$g" camwall-nvr; done
mkdir -p /var/lib/camwall-nvr
[ -f /var/lib/camwall-nvr/config.json ] || cp /opt/camwall-nvr/config.example.json /var/lib/camwall-nvr/config.json
chown camwall-nvr:camwall-nvr /var/lib/camwall-nvr /var/lib/camwall-nvr/config.json
chmod 750 /var/lib/camwall-nvr
firewall open

systemctl daemon-reload
systemctl enable --now camwall-nvr
echo "CamWall NVR is running on port 8089. Open http://localhost:8089/ on this computer for the pairing code."
command -v ffmpeg >/dev/null || echo "Install ffmpeg 6 or later (e.g. 'apt install ffmpeg'): the NVR can't record without it."
