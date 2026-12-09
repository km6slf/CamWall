# Installing on Windows

Windows 10 (1809 or later) or Windows 11, 64-bit. See [requirements](requirements.md) for everything the
installer changes.

## Installer (recommended)

1. Download `CamWall-<version>-windows-x64-setup.exe` and run it. Windows asks for administrator approval.
2. Options:
   - **Install ffmpeg with winget**: tick it unless ffmpeg is already installed. Needed for live video and
     for name/time stamps on saved snapshots. See [ffmpeg](#ffmpeg) below.
   - **Desktop shortcut**.
   - **Start CamWall when Windows starts**: off unless you tick it. You can change it later in CamWall
     (**Settings > Add-ons > Start when this computer starts**). See [Starting with Windows](#starting-with-windows).
3. When it finishes, the browser opens **http://localhost:8088/settings#users**. Create the **admin** account.
   Until you do, only this computer can open CamWall.
4. Add cameras: **Settings > Find cameras** (inspect an address, scan your network, or add an RTSP, snapshot or MJPEG URL, with make and model templates;
   see [Adding cameras](cameras.md)).
   On an AREDN mesh, turn on **Settings > Network > AREDN mesh discovery** and see the
   [AREDN guide](aredn.md).

CamWall now runs as the Windows service **CamWall**. The installer starts it right away; whether it also starts
with Windows (before anyone logs in) is your choice, see below. The **CamWall** shortcut opens the wall in your
browser.

### Starting with Windows

By default CamWall and its add-ons don't start when Windows starts: their services are installed with the startup
type **Manual** and started once at the end of the install. To have them start with Windows:

- tick **Start CamWall when Windows starts** in the installer (the CamWall NVR and CamWall AI installers have the
  same box for their own service), or
- in CamWall, **Settings > Add-ons > Start when this computer starts**: one box each for CamWall and for the add-on
  services installed on this computer. The page shows the current setting.

On, the service's startup type is **Automatic (Delayed Start)**; off, **Manual**. A service set to **Disabled** (in
Services, `services.msc`) is left alone and shown as such. An upgrade keeps the setting: running the installer again
shows the box ticked or not as the service is set now, and changing the box changes it (a silent install, `/SILENT`,
leaves it as it is). With CamWall starting with Windows and **Start add-ons with CamWall** on, the add-ons on this
computer start too, even if they don't start with Windows themselves.

CamWall's service account (`NT SERVICE\CamWall`) has no right to change a service. The settings box asks the
**CamWall Startup Helper** scheduled task, which the installer adds: it runs as SYSTEM, reads one request from
CamWall's data folder and can only switch the services CamWall, CamWallNVR and CamWallAi between Automatic (delayed)
and Manual. An administrator can do the same by hand:

```bat
sc config CamWall start= delayed-auto      & rem start with Windows
sc config CamWall start= demand            & rem don't (CamWallNVR, CamWallAi likewise)
```

The portable copy isn't a service, so it starts when you start it; the settings box explains that instead of
showing a switch.

### Letting other devices connect

The installer already allows connections from private networks (home LAN, AREDN mesh 10.x, VPNs such as
Tailscale) on networks Windows calls **Private** or **Domain** (the same network types as CamWall NVR's and CamWall
AI's installers), plus mDNS (UDP 5353, this network segment only) so other devices find `camwall.local`. If a
network is marked **Public** (Windows Settings > Network &
internet > the network > Network profile type), devices on it can't connect until you mark it Private, or tick
"Public" in Settings > Network (not recommended on networks you don't control).

Change the port, allowed networks or network types in **Settings > Network > Network access** and press
**Apply to Windows**: the CamWall Network Helper updates the firewall rule without a prompt. Port changes need
**Restart CamWall** (button on the same page).

Other devices then use `http://<this computer's address>:8088/`, or `http://camwall.local:8088/` on the same LAN.

### ffmpeg

winget, run from the installer, unpacks ffmpeg so that only the installing user, Administrators and SYSTEM can read
it, which the service accounts (`NT SERVICE\CamWall`, `CamWallNvr`, `CamWallAi`) are not. So each CamWall installer
(CamWall, NVR, AI) runs `tools\windows\Install-Ffmpeg.ps1`, with or without the winget option: it gives Users read
and run access to winget's ffmpeg folder and copies `ffmpeg.exe` and `ffprobe.exe` to
`C:\Program Files\CamWall ffmpeg`, which the three programs look in before the PATH. The NVR and AI installers use
an ffmpeg that CamWall's installer set up. The copy goes with the last CamWall program uninstalled. After a winget
upgrade of ffmpeg, run any CamWall installer again to refresh the copy.

Where the programs look: `"ffmpeg"` in `config.json`, next to the program, `C:\Program Files\CamWall ffmpeg`, the
PATH, winget's package folders, `C:\ffmpeg\bin`. Links (winget's `WinGet\Links`) are followed to the real file, and
an ffmpeg the service can't open or start is skipped with a line in the log, for example `config.json "ffmpeg":
C:\...\ffmpeg.exe: access denied (...); looking for another ffmpeg`.

### Upgrading and uninstalling

Run a newer installer over the old one: settings, accounts and cameras are kept. Uninstall from **Settings >
Apps** (or Control Panel). It stops the service and waits for it, removes the service, firewall rules and helper
task, and asks whether to delete the
data in `C:\ProgramData\CamWall`.

### Forgotten admin password

In an administrator command prompt:

```
"C:\Program Files\CamWall\CamWall.exe" --home "C:\ProgramData\CamWall" --reset-admin admin
sc stop CamWall & sc start CamWall
```

## Portable (no installation)

1. Unzip `CamWall-<version>-windows-x64-portable.zip` anywhere (e.g. a USB stick).
2. Run **CamWall.cmd**. The wall opens in your browser; keep the black window open (closing it stops CamWall).
3. The first time, Windows Defender Firewall asks whether CamWall may communicate on private networks: **Allow**.

Data stays in the folder (`config.json`, `data\`). The portable copy runs as you, so it stops when you log off.

## Upgrading from CamWall 1.x (PowerShell version)

1. Stop the old CamWall (close its `run.cmd` window).
2. Install 2.x.
3. Stop the service (`sc stop CamWall`), copy the old `data\settings.json`, `data\cameras.json` and `data\snap\`
   into `C:\ProgramData\CamWall\data\`, and start it again (`sc start CamWall`).
4. Accounts and cameras carry over. Camera passwords were encrypted for your Windows account and can't be read
   by the service: re-enter them under **Settings > Camera logins** (and per camera if you typed one there).
5. Remove the old firewall rule if you added one ("CamWall (TCP 8088)"): the 2.x installer replaces it with a
   rule tied to CamWall.exe.
