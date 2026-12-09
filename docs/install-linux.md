# Installing on Linux

64-bit x64 or ARM64 with systemd: Debian 11+, Ubuntu 20.04+, Raspberry Pi OS 64-bit, Fedora, RHEL/Alma/Rocky 9
and similar. See [requirements](requirements.md) for everything the package changes.

## Debian, Ubuntu, Raspberry Pi OS (.deb)

```sh
sudo apt install ./camwall_<version>_amd64.deb      # or _arm64.deb on a Raspberry Pi / ARM board
sudo apt install ffmpeg                              # recommended: live video and snapshot stamps
```

CamWall starts right away as the systemd service `camwall`. It doesn't start at boot unless you turn that on; see
[Starting at boot](#starting-at-boot).

**Create the admin account.** On a desktop, open http://localhost:8088/ and use Settings > Users. On a computer
without a screen (Raspberry Pi, mini PC, server):

```sh
sudo -u camwall camwall --reset-admin admin          # asks for the new password
sudo systemctl restart camwall
```

Then open `http://<this computer's address>:8088/` from another device and log in. (Until an admin account
exists, CamWall answers only on the computer itself.)

## Other distributions (tarball)

```sh
tar xzf camwall-<version>-linux-x64.tar.gz           # or -linux-arm64
cd camwall-<version>-linux-x64
sudo ./install.sh                                    # sudo ./install.sh --uninstall to remove
```

`install.sh` does the same as the .deb: `/opt/camwall`, the `camwall` account, the systemd service, the
firewall helper and its sudoers rule. Install ffmpeg with your package manager (`dnf install ffmpeg` needs RPM
Fusion on Fedora/RHEL).

## Firewall and network access

- **ufw** (Ubuntu, Raspberry Pi OS) or **firewalld** (Fedora, RHEL): CamWall opens its port itself, only from the
  networks allowed in **Settings > Network > Network access** (by default private ranges: LAN, AREDN mesh 10.x,
  VPN/CGNAT 100.64.x, IPv6 local). Changes there are applied with **Apply to Linux**; port changes also need
  **Restart CamWall**.
- **No firewall active** (common on Raspberry Pi OS and minimal installs): nothing to do; CamWall's own
  "who may connect" setting still applies.
- **nftables/iptables managed by hand**: allow TCP 8088 (or your port) yourself.

Ports below 1024 (e.g. 80, so AREDN service links need no port) work: the service has `CAP_NET_BIND_SERVICE`.

## GPU video encoding

- **Intel / AMD**: install the VA-API driver (`intel-media-va-driver-non-free` or `mesa-va-drivers`) and check
  `vainfo`. The `camwall` user is in the `video`/`render` groups. Another render device than
  `/dev/dri/renderD128`: set `"vaapiDevice"` in `/var/lib/camwall/config.json`.
- **NVIDIA**: the proprietary driver with NVENC, and an ffmpeg built with NVENC (most distribution builds are).
- Check **Settings > Network > Video encoding** after a restart to see which encoders CamWall found.

## Managing the service

```sh
systemctl status camwall
sudo journalctl -u camwall -f              # service messages
sudo tail -f /var/lib/camwall/data/camwall.log
sudo systemctl restart camwall
```

Settings live in `/var/lib/camwall/config.json` (startup defaults) and `/var/lib/camwall/data/settings.json`
(written by the Settings page). Uninstall with `sudo apt remove camwall` (keeps data) or `sudo apt purge camwall`
(removes data and the `camwall` account).

## Starting at boot

By default CamWall and its add-ons don't start when the computer starts: the packages and `install.sh` start the
service once, at install, without enabling it. To have it start at boot:

- in CamWall, **Settings > Add-ons > Start when this computer starts**: one box each for CamWall and for the add-on
  units installed on this computer (`camwall-nvr`, `camwall-ai`); the page shows the current setting. The CamWall
  package's sudoers file lets the `camwall` account run exactly `systemctl enable` and `systemctl disable` for
  `camwall.service`, `camwall-nvr.service` and `camwall-ai.service`, nothing more; or
- by hand:

```sh
sudo systemctl enable camwall          # start at boot (camwall-nvr, camwall-ai likewise)
sudo systemctl disable camwall         # don't
```

Neither starts nor stops the service. An upgrade keeps your choice: an enabled unit stays enabled, and the service
is started again after the upgrade if it is enabled or was running before it. A masked unit (`systemctl mask`) is
left alone. With CamWall starting at boot and **Start add-ons with CamWall** on, the add-ons on this computer start
too, even when their own units aren't enabled.

In a container, the container's restart policy decides (`--restart unless-stopped`); the settings box says so.

## Upgrading from a CamWall 2.2 development build

Development builds of CamWall AI from before the first release were numbered 1.0.0-dev, which is higher than the
released 0.1.x, so `apt upgrade` and `apt install` treat a release as a downgrade. On a computer that had such a build,
install the release package directly, allowing the version to go down once:

```sh
sudo apt install --allow-downgrades ./camwall-ai_<version>_amd64.deb
```

Settings, pairing and the AI's data are kept. Later releases then upgrade normally. Released CamWall, NVR and AI
packages are never affected.
