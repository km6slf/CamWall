# CamWall NVR

CamWall NVR is the recording add-on for CamWall 2.2. It records the cameras CamWall tells it to record and keeps
the footage on its own disk. It plays recordings back on a timeline, exports clips, and runs deployments (plan,
run, close-out with an evidence package). While it is paired, it also keeps the camera clocks.

You manage cameras and users in CamWall. The NVR gets the camera list and a copy of the accounts from CamWall. See
[Add-ons](addons.md) for pairing, permissions and what CamWall shares.

## Install

| System | Package | Runs as |
|---|---|---|
| Windows 10/11 x64 | `CamWallNVR-<v>-windows-x64-setup.exe` | service `CamWallNVR`, virtual account `NT SERVICE\CamWallNvr` |
| Debian/Ubuntu (amd64, arm64) | `camwall-nvr_<v>_<arch>.deb` | systemd unit `camwall-nvr`, user `camwall-nvr` |
| Other Linux | `camwall-nvr-<v>-linux-<arch>.tar.gz`, then `sudo ./install.sh` | the same |
| macOS | `camwall-nvr-<v>-macos-<arch>.tar.gz`, then `sudo ./install.sh` | launchd daemon, hidden user `_camwallnvr` |
| Docker | `packaging/docker/docker-compose.nvr.yml` | container `camwall-nvr`, host networking |

The installers start the NVR right away but don't set it to start with the computer (Windows: startup type Manual,
unless you tick **Start CamWall NVR when Windows starts**; Linux: the unit isn't enabled). CamWall starts it when
CamWall starts ([Starting the add-ons with CamWall](addons.md#starting-the-add-ons-with-camwall)), and **Settings >
Add-ons > Start when this computer starts** in CamWall turns starting at boot on or off. On a Mac the launchd daemon
still starts with the Mac.

After installing, open `http://localhost:8089/` on the NVR computer. It shows a pairing code. In CamWall, open
**Settings > Add-ons**, find the NVR (or type its address) and enter the code. Without a screen (Docker, a server),
`CamWallNVR --pair-code` prints the code ([Add-ons](addons.md#pairing)). Then turn on **Record with NVR**
for each camera in CamWall.

Data lives in `%ProgramData%\CamWallNVR` (Windows), `/var/lib/camwall-nvr` (Linux) or
`/Library/Application Support/CamWallNVR` (macOS). Recordings go to `recordings/` there unless `config.json` sets
`"recordings"` to another folder. On Linux and macOS, give the service user (`camwall-nvr`, `_camwallnvr`) write
access to that folder.

## Requirements

- **ffmpeg 5.1 or later** (Debian 12 has 5.1, Ubuntu 24.04 has 6.1). Older versions, such as Debian 11's 4.3, are
  not tested. The Windows installer can install it with winget. The .deb recommends the `ffmpeg`
  package. On other systems, install it yourself or set `"ffmpeg"` in `config.json`. The NVR also looks for an
  `ffmpeg` next to its program.
- **A video encoder.** The NVR always compresses. At startup it tests every encoder by re-encoding a short 1080p30
  H.264 clip (and an H.265 one when ffmpeg can make it) with the real recording arguments, first decoding in
  software, then with each hardware decoder that suits the encoder (NVENC: `cuda`, `d3d11va`; Quick Sync: `qsv`,
  `d3d11va`; AMF: `d3d11va`, `dxva2`; Linux: `cuda`, `qsv`, `vaapi`; VA-API: `vaapi`, with the pictures kept on
  the GPU from decoder to encoder). Recordings use the first hardware decoder
  that passed (`-hwaccel cuda`, never `auto`, which crashed ffmpeg under a Windows service account), or software
  decoding. VA-API encoders use quality-capped VBR (QVBR) where the driver has it, else capped VBR (Intel's driver
  has no QVBR for AV1); the Status page says which, and why an encoder failed (ffmpeg's first error line). A
  recorder whose hardware decoding fails twice in a row decodes in software, still encoding in
  hardware, before it falls back to copying the camera stream. The Status page shows the encoders, the decoder
  each uses and what was tried. Its order of preference:
  1. AV1 in hardware: NVIDIA RTX 40 series or later (`av1_nvenc`), Intel Arc or Core Ultra (`av1_qsv`), AMD
     RX 7000 or Ryzen 7040 or later (`av1_amf`), or VA-API on Linux (`av1_vaapi`).
  2. H.265, then H.264, in hardware.
  3. SVT-AV1 in software (`libsvtav1`), only while the CPU test says it keeps up.
  4. Copy without re-encoding. The NVR re-encodes these segments to AV1 later, in the background. A segment that
     fails is tried 3 times; when the same error comes 3 times in a row, the background job waits 1, 2, 4 ... up
     to 30 minutes before trying again.

  Consumer NVIDIA cards allow about 8 encoder sessions at once. The NVR spreads cameras across the encoders it
  has (`encoderSessions` in `config.json`).
- **Disk.** At `Normal` quality, AV1 is capped at 300 kbit/s for a sub stream (about 3.2 GB a day) and 1.3 Mbit/s
  for a 1080p main stream (about 14 GB a day). H.265 takes 1.4 times that and H.264 twice that. `Low` is 0.6
  times and `High` 1.8 times. Retention (days, size and a free-space guard) is in `config.json` under
  `"retention"`. By default footage is kept 30 days and **at most half of the recordings drive in total**
  (`retention.totalGb`: not set or `null` = this default, `0` = no total limit), so a default install on the system
  disk can't fill it. On a drive that is already fuller, the default is lowered to what fits: the recordings now
  plus the free space, less the disk guard's reserve (`diskGuardPercent`, 10%). The top of
  the Status page shows what the settings come to at the current recording rate: the size of 30 days of footage,
  and how many days the limit actually leaves room for.

## Network and ports

| Direction | Port | What for |
|---|---|---|
| Inbound | TCP 8089 | web pages, CamWall's service calls, relays, playback (`"port"` in `config.json`) |
| Inbound/outbound | UDP 5353 multicast (this network segment only) | mDNS: announces `_camwall-nvr._tcp` so CamWall's **Find add-ons on this network** sees it. `"mdns": false` turns it off |
| Outbound | the cameras' RTSP (usually TCP 554) and ONVIF (usually TCP 80) | recording and camera clocks |
| Outbound | CamWall's port (8088) and CamWall AI's (8090) | signed service calls |

The Windows installer adds two firewall rules for `CamWallNVR.exe`: TCP 8089 from private address ranges, and UDP
5353 from the local subnet. Both apply on private and domain networks only. Uninstalling removes them.

## Permissions

- The service runs under its own account (above), never as an administrator or root. Its data folder is readable
  only by that account, SYSTEM/root and administrators. The folder holds the pairing secrets, the encrypted account
  copy and the footage.
- On Linux the account is added to the `video` and `render` groups for VA-API, Quick Sync and NVENC.
- Signing in: from a CamWall **Recordings** link (a signed 5-minute link that works once), or directly with a
  CamWall user name and password. The NVR checks those against its copy of CamWall's accounts. Users need the
  *view recordings* permission. *export clips* and *manage deployments* unlock exports and deployments. Admins
  have them all.

## What crosses an RF link

When CamWall and the NVR are on different sites joined by an AREDN link, these cross the link:

- Signed service calls: the camera list (without camera logins, unless an admin allows it for this NVR), events,
  clock readings, and the relay list. These are small JSON messages, every 60 seconds or on change.
- Live video only for cameras set to **Live video through the NVR**. The NVR's relay crosses once, and CamWall
  shares it with every viewer.
- Playback and exports, only while someone watches or downloads them.
- Not the account copy. CamWall sends accounts only on a local LAN, so on a routed link, sign in to the NVR from
  CamWall's **Recordings** link.

Recording itself stays local. The NVR should sit on the same LAN as the cameras it records, so camera streams
never cross the RF link.

## Main stream: always, or around motion or alerts

Each camera records the **Sub** stream, the **Main** stream, **Both**, or nothing (**SD**, the camera's own card). Set it in
CamWall's camera editor, or per camera in a deployment's kit, which wins while the deployment runs.

**Keep main** says when the main stream is kept:

- **Always** (the default).
- **Around motion**: the NVR's own picture-change measure, taken from the sub-stream when both are recorded.
- **Around alerts**: CamWall AI events and operator notes.
- **Motion or alerts.**

The main stream is still recorded throughout, so the seconds before a trigger are there. A 10-second piece is kept
when a trigger falls from 30 s before it starts to 10 s after it ends. Otherwise it's deleted once there has been time
to decide (60 s, so late AI events still count). Choose **Both** with a trigger so the sub-stream covers the time in
between. The ICS 214 and the evidence package say which cameras kept the main stream only around triggers. The
status page counts pieces kept and deleted and the space freed.

Config (`config.json`): `mainKeep: { preSeconds: 10, postSeconds: 30, decideSeconds: 60 }`, and `motionFraction`
(default 0.02, the share of the picture that must change).

The encoder still runs all the time for a held main stream: this saves disk, not encoder sessions.

## Deployment storage limit

Ordinary retention never deletes a *running* deployment's footage, so without a limit a long deployment can fill the
drive. Set **Storage limit (GB)** when you set up a deployment. The form suggests half the free space and refuses a limit
the drive can't hold: free space, plus what the deployment already uses, less the disk guard's 10%. The NVR checks every
15 seconds and warns at 80%. The warning shows in the NVR's status, which CamWall shows too.

**When the limit is reached:**

- **Delete the lowest-priority footage** (the default), down to 95% of the limit. It deletes in this order:
  1. footage with no alert;
  2. footage near Low alerts;
  3. footage near Medium alerts.

  Within each, the oldest goes first, and the main stream before the sub-stream. Footage within 30 s of a High alert,
  an escalated alert or a note is never deleted; dismissed alerts don't count. If only that footage is left, recording
  stops.
- **Delete the oldest footage**, whatever it shows.
- **Stop recording** the deployment's cameras. This is logged as a gap in the recording.

Raising the limit lets recording resume. Every deletion is logged and audited, and CamWall AI is told, as with
retention. The preflight check warns when no limit is set, or when the planned hours need more than the limit.

**Last resort for the computer.** Below `retention.criticalPercent` free (default 3%), the NVR deletes footage anywhere
in the same priority order, running deployments included. If that isn't enough, it stops all recording until the drive
is back above 5% free.

## Timeline markers

Under the recording bar the timeline shows:

- **Events:** CamWall AI alerts and NVR motion, coloured by severity.
- **Face watch matches:** violet diamonds, outlined when confirmed. Only users with the *face search* permission see
  them, and CamWall AI checks that against its own account copy. The NVR gets times, watch labels and review states,
  never faces. Each viewing is written to the face watch audit log, at most every 10 minutes per user and camera.
- **Notes:** blue ticks above the bar.

Hover over a marker for what it is; click it to play from 5 seconds before.

## AI overlays on playback

With CamWall AI paired, **AI overlays** appears beside the stream selector. Tick it to draw the AI's boxes over
the recording, as on CamWall's wall: box and label coloured by kind (person, vehicle, bag...), track number and
confidence, and thicker red, orange or yellow boxes with the alert name for people in an alert. The choice is
remembered in the browser. The boxes follow play, pause, speed and seeks, and fit both Main and Sub.

The boxes come from CamWall AI's box history (see [CamWall AI](ai.md#box-history)): about 5 frames a second while
something is tracked, kept 7 days by default. Footage older than that, or recorded while the AI wasn't analysing the
camera, plays without boxes. Boxes are placed between the two analysed frames around the picture (a track's box is
moved in proportion); nothing is drawn when no analysed frame is within about 300 ms of the picture.

The NVR and the AI both stamp a picture with when its packets came off the network (ffmpeg's `-debug_ts` packet
times), not when a decoder or encoder finished with it, so the AI's times match the recording's. `aiBoxLagMs`
(default 0) is a manual trim taken off the AI's times: raise it if boxes trail moving people, lower it if they lead.

`GET /api/boxes?camera=&from=&to=` (*view recordings*; times in UTC ms, at most 2 minutes) returns
`{ok, frames:[{utc, boxes:[[x1, y1, x2, y2, label, track, score(, severity, alert)]]}], intervalMs}` with corners
normalised 0..1. Without a paired AI it returns no frames and `note`.

## Deployment rules

**Face recognition rules** (deployment setting): *Washington (RCW 43.386)* applies the rules as built: a Tracking
search or Live watch for a government agency needs a recorded basis. *California and other jurisdictions* (the default,
or config `jurisdiction`) and *Other / none* don't add that rule. Whichever is chosen, some states, counties and cities
prohibit or restrict face recognition (several California cities ban its use by government), so turning face search on
needs the acknowledgement ticked: the admin has checked local law and the sponsoring agency's policy. It is stored with
who and when, and written to the audit log (`deployment.face_ack`). A copied deployment starts with face search off.
CamWall AI reads the rules and the acknowledgement from `GET /api/svc/deployment-policy` (`jurisdiction`, `faceAck`).

**"Find this person everywhere"** (body re-identification, not faces): on by default, off by default for a government
agency, set per deployment.

**Restroom areas**: a kit camera whose position (or profile) names a restroom, toilet, porta-potty, locker or changing
room gets a notice and a preflight item: aim it so restroom interiors are never visible, and follow local ordinances.

**AI language model**: there is no standard model, because hardware differs. Each deployment's admin chooses and tests
one in CamWall AI (its Language model page). The preflight item *AI language model chosen and tested* reads CamWall AI's
`GET /api/svc/health` `llm` object (green when configured, reachable and tested; it can be waived). The model in use is
recorded when the deployment starts and closes, and goes into the ICS 214 log and the report.

**Recording sound**: Status > Recording has a Sound column per camera (CamWall's `recordAudio`). Sound is recorded as
Opus in the same segments and plays back with the Sound button. Recording conversations can need everyone's consent
(California requires all parties' consent for confidential conversations): record sound only where allowed and post a
notice. The live relay to CamWall stays video-only.

## Time sources and GPS

The deployment log records the NVR's time source. With a GPS receiver the NVR checks its own clock against GPS:

| `gps` | Source |
|---|---|
| `COM3`, `serial:COM3`, `serial:/dev/ttyACM0:4800` | NMEA from a serial or USB receiver (`gpsBaud`, default 9600) |
| `tcp:<host>:<port>` | raw NMEA over TCP (a serial-to-network bridge, a phone app) |
| `gpsd`, `gpsd:<host>[:<port>]` | gpsd's JSON (default `127.0.0.1:2947`), with PPS/TOFF when gpsd has them |

The page header shows the GPS state and the offset. With a fix and the clock within `gpsMaxOffsetMs` (default 1000),
the preflight time item turns green by itself and GPS is the recorded time source. If the clock is further off, a
warning asks you to set it. NMEA alone is good to about half a second (sentences arrive late). gpsd's PPS is good to
about a millisecond. The NVR does not set the clock itself.

**Linux: discipline the clock with chrony and gpsd** (recommended for field kits):

```
sudo apt install gpsd chrony
# /etc/default/gpsd:  DEVICES="/dev/ttyACM0"  GPSD_OPTIONS="-n"
# /etc/chrony/chrony.conf, add:
refclock SHM 0 refid GPS precision 1e-1 offset 0.2 delay 0.2
refclock SHM 1 refid PPS precision 1e-7 lock GPS     # with a PPS wire
makestep 1 -1                                         # step the clock whenever it is more than 1 s off
sudo systemctl restart gpsd chrony; chronyc sources -v
```

Then set `"gps": "gpsd"` so the NVR shows and logs it. On Windows, set the clock from GPS with a tool such as the
Meinberg NTP service or NMEA-aware time software. The NVR's own check works the same.

## SD-card footage

**Import** (deployment page, *manage deployments*): from a folder on the NVR computer (a card reader) or files uploaded
from the browser. Start times come from the file name (Hikvision `ch01_<start>_<end>` and `<ip>_01_<time>`,
Dahua/Amcrest `YYYY-MM-DD/.../HH.MM.SS-HH.MM.SS[M]...`, Reolink `RecM01_<date>_<start>_<end>`, or any date and time in
the name), else from the container's `creation_time`. The camera's local time becomes UTC with its time zone: the
import's setting, else the zone the camera reported over ONVIF, else CamWall's camera setting, else the deployment's.
The clock-offset log then moves it onto the NVR's clock. The offset is interpolated between the readings of the
interval the footage falls in (readings count for `importGraceMinutes`, default 15, either side). A file that runs over
a step change (a clock set or reset) is split at the step. Footage outside every interval keeps the nearest offset and
is marked **time unverified**: hatched on the timeline, and written into export sidecars and the ICS 214. Pieces are
stored as segments with source `sd-import` and are re-encoded to AV1 later. Footage the NVR already has for that camera
and stream is skipped. `importRoots` limits folder imports to listed folders.

**Full-quality clips for Medium and High events**: when the NVR has only the sub-stream around such an event, it asks
the camera's SD card for the main stream (10 s either side) once the camera has been quiet (`sdFetch`: `delaySeconds`
60, `quietSeconds` 120, optional `quietHours` "22:00-06:00"). It tries ONVIF Profile G first (FindRecordings,
GetReplayUri, RTSP replay with `Require: onvif-replay`, `Range: clock=` and `Rate-Control: no`), then Hikvision ISAPI,
then Dahua playback. The transfer is capped per camera (`cameras.<id>.sdFetchKbps`, else `sdFetch.kbps`, default 4000).
Clips are stored as Main segments with source `sd-fetch`, kept at full quality.

The preflight item *SD cards present, free space, recording on* checks automatically where the camera answers
Profile G (recording now) or the Hikvision or Dahua storage API (card state, free space). Other cameras stay a manual
check.

## Mesh viewers

Viewers in the AREDN ranges (`meshNetworks`, default `10.0.0.0/8`, and not on a directly attached network) get
playback as an on-demand transcode, 640x360 (`meshHeight`), AV1 at about 150 kbit/s (`meshKbpsAv1`) or H.264 at about
300 (`meshKbpsH264`), and never more than half of the recording's own bit rate, so it is always much smaller.
Sound is kept. **Full quality** in the player loads the recording as stored. `meshLoopback: true`
treats this computer as a mesh viewer (for testing).

## Exports

**Burn in name and time** re-encodes the clip (H.264) with the camera name and the NVR's time (UTC, local or both)
drawn on each frame. The sidecar records `stamp`. Clips include sound when every piece has it. `stampFont` picks the
font file. The NVR checks that the stamp is really in the picture (the clip's first frame against the recording, in
the stamp's corner; the sidecar's `stamp.stampCheck` is the difference found) and doesn't keep a clip without it.
If the hardware encoder fails or loses the stamp, the clip is made with `libx264` instead.

The **ICS 214** draft comes as PDF, editable text and HTML (deployment page, and in the evidence package). It includes
CamWall AI's shift summary and hourly summaries, SD imports and the time source.
The NVR fills in the incident, operational period and activity log (start and close, events marked Reviewed or
Escalated, operator notes, SD imports, CamWall AI's summaries). The people boxes are left blank for the operator:
3-5 (name, ICS position, home agency), 6 (resources assigned) and 8 (prepared by, position, signature, date). The
cameras and their positions are listed in an attachment after box 8.

## Handing data to the agency

Volunteer groups work under their sponsoring agency's policies and shouldn't keep footage long term. Hand the data to
the agency's storage as soon as practical, then delete it from the NVR.

**Export to USB** (deployment page, after close-out): pick a removable drive (Windows removable drives, Linux
`/media` and `/run/media` mounts, macOS `/Volumes`; `usbDrives` in config adds folders). The NVR checks the free space
first (and FAT32's 4 GB file limit), then copies everything: recordings as stored (with `recordings.csv`), events,
summaries, notes, the audit log, the clock-offset log, imports and SD fetches, the ICS 214 (HTML, PDF, text), evidence
packages and exported clips, a `manifest.json` and `SHA256SUMS.txt`. It reads every file back and checks its SHA-256
before marking the export verified.

**Delete this deployment's data from the NVR now** (explicit confirmation: type the name) deletes the deployment's
recordings (footage another deployment still holds is kept), events, notes, summaries and exported files. The
deployment's report is kept, with which USB export it was handed over on, and the deletion is in the audit log
(`deployment.purge`). Without a verified USB export it asks again before deleting.

## Service contracts with CamWall AI

All signed; times are on the sender's clock.

| Call | Direction | |
|---|---|---|
| `POST /api/svc/shift-summary {deployment, name, fromUtc, toUtc, tz}` | NVR to AI | at close-out and "Ask again"; 5 minute timeout (`shiftSummaryTimeoutMs`); reply `{text, eventIds, hourly:[{fromUtc,toUtc,text}]}` stored as 'shift' and 'hour' summaries; 404 noted |
| `GET /api/svc/deployment-policy?camera=&utc=` | AI to NVR | `{deployment: {id, name, state, isGovernment, faceMode, faceBasis, faceRef, reidAllowed, jurisdiction, faceAck, startUtc, endUtc}}` |
| `POST /api/svc/retention {deletions:[{camera, fromUtc, toUtc, reason} or {camera, beforeUtc, reason}]}` | NVR to AI | whenever footage is deleted and no stream of that camera is left; queued and retried for 7 days |
| `POST /api/svc/audit {user, action, detail}` | AI to NVR | one row (or `{entries:[...]}`) |
| `GET /api/svc/health` | NVR to AI | `llm` for the preflight |

The header's **Search** link opens CamWall AI's `/search.html?deployment=<id>&camera=<id>` when an AI is paired.

## Configuration

`config.json` in the data folder (see `packaging/nvr.config.example.json`):

| Key | Default | Meaning |
|---|---|---|
| `port` | 8089 | web port |
| `viewerUrl` | none | the address browsers use for this NVR, if it differs from what CamWall uses |
| `recordings` | `<data>/recordings` | where footage goes |
| `segmentSeconds` | 10 | length of a recording segment |
| `encoder` | `auto` | force one encoder (`av1_nvenc`, `libsvtav1`, `copy`, ...) |
| `quality` | `Normal` | `Low`, `Normal` or `High` |
| `encoderSessions` | per family | session limits per encoder family |
| `vaapiDevice` | `/dev/dri/renderD128` | the VA-API device (Linux), e.g. `/dev/dri/renderD129` when a second GPU comes first |
| `motion` / `motionFraction` | `auto` / 0.02 | motion marks on the timeline |
| `clockSync` | true | set camera clocks that are more than 2 s off, while CamWall's "Keep camera clocks right" is on too and the NVR's time is known good ([time](time.md#automatic-sync)); false: never |
| `clockKeeper` | false | keep camera clocks even while not paired |
| `retention` | 30 days | `days`, `maxGb` (per camera), `totalGb` (all footage; `null` = half the drive, at most what fits above the disk guard; `0` = none), `eventDays`, `diskGuardPercent` |
| `mdns` / `mdnsName` | true / host name | mDNS announcement and its name |
| `meshNetworks` | `10.0.0.0/8` | addresses treated as mesh (RF) rather than LAN |
| `aiBoxLagMs` | 0 | manual trim for playback overlays: ms taken off CamWall AI's times (raise if boxes trail) |
| `gps` / `gpsBaud` / `gpsMaxOffsetMs` | none / 9600 / 1000 | GPS time source (see Time sources and GPS) |
| `jurisdiction` | `ca` | default face recognition rules for new deployments: `wa`, `ca` or `other` |
| `meshLoopback` / `meshHeight` / `meshKbpsH264` / `meshKbpsAv1` | false / 360 / 300 / 150 | reduced playback for mesh viewers |
| `stampFont` | system font | font file for burned-in names and times |
| `importGraceMinutes` / `importRoots` | 15 / any | SD import: how far a clock reading counts; folders imports may read |
| `sdFetch` | on | `enabled`, `kbps` (4000), `delaySeconds` (60), `quietSeconds` (120), `quietHours`, `preSeconds`/`postSeconds` (10), `maxSeconds` (600), `attempts` (5), `archive` (false) |
| `cameras.<id>.sdFetchKbps` | `sdFetch.kbps` | per-camera cap for SD fetches |
| `shiftSummaryTimeoutMs` | 300000 | how long CamWall AI may take for the shift summary |
| `usbDrives` | none | extra folders offered as USB export targets (testing, or a USB disk Windows reports as fixed) |

## Development

`CAMWALL_NVR_DEVCAMS=<path to a JSON camera list>` runs the NVR without CamWall. It records the cameras in that
file and treats every request from this computer (loopback) as an admin.

> **Never set `CAMWALL_NVR_DEVCAMS` on a real install.** It bypasses sign-in for anyone on the NVR computer and
> ignores CamWall's camera list.

Test tools in `tools/nvr-dev` (not shipped): `mock_profile_g.py`, a mock ONVIF Profile G camera whose replay URI
points at an RTSP stream you publish (e.g. to mediamtx); `nmea_sim.py`, an NMEA or gpsd-JSON GPS over TCP with a set
offset; `stub_ai.py`, a stand-in CamWall AI for the service contracts (shift summary, health, retention, and signed
calls to the NVR).

To run several installs on one computer, give each its own home and port:
`CamWallNVR --home <folder>`, with `"port"` in that folder's `config.json`.
