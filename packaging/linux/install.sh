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

systemctl daemon-reload
systemctl enable --now camwall
echo "CamWall is running: open http://localhost:8088/ on this computer to create the admin account."
command -v ffmpeg >/dev/null || echo "Tip: install ffmpeg (e.g. 'apt install ffmpeg' or 'dnf install ffmpeg') for live video and snapshot stamps."
