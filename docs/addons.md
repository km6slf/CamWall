# Add-ons: CamWall NVR and CamWall AI

CamWall 2.2 can pair with two optional add-ons, installed separately (on this computer or another one):

- **CamWall NVR** records cameras and plays recordings back.
- **CamWall AI** watches cameras, raises events (for example "Fallen person") and searches recordings.

CamWall stays the hub. It owns the camera list and the user accounts. It pairs with each add-on and introduces
the add-ons to each other. You keep managing cameras and users in CamWall.

## Pairing

CamWall looks for add-ons whenever Settings opens and whenever the **Add-ons** tab is shown. It asks this computer
directly (the usual ports, 8089 for the NVR and 8090 for CamWall AI) and the local network segment (mDNS). A notice
at the top of Settings lists any add-on found but not yet paired.

**An add-on on the same computer** pairs with one click: **Pair now**. CamWall gets the pairing code from the add-on
itself. The add-on hands its code only to a request from its own computer, so this gives nothing to anyone who
couldn't already read the code off the add-on's screen. CamWall then calls the add-on on 127.0.0.1. Browsers on other
computers are sent to this computer's LAN address, shown as **Viewers open** (edit it if they reach the computer
another way, for example by its AREDN mesh address).

**An add-on on another computer:**

1. On the add-on's computer, open the add-on's page and click **Pair**. It shows an 8-character code for 5 minutes.
2. In CamWall, open **Settings > Add-ons**. Click **Pair...** beside the add-on if it was found, or type its address.
   Enter the code and click **Pair**.

**An add-on without a screen** (in Docker, or on a server): run the add-on's program with `--pair-code` on its
computer. It prints the current code, the same one its page shows:

```sh
docker exec camwall-nvr /opt/camwall-nvr/CamWallNVR --pair-code     # NVR in Docker
docker exec camwall-ai /opt/camwall-ai/CamWallAI --pair-code        # CamWall AI in Docker
sudo -u camwall-nvr /opt/camwall-nvr/CamWallNVR --pair-code         # NVR from the Linux package
sudo -u camwall-ai /opt/camwall-ai/CamWallAI --pair-code            # CamWall AI from the Linux package
```

**Open** beside a paired add-on opens its page signed in as you, with a single-use link.

### Viewer address (Docker bridge networks, NAT, reverse proxies)

CamWall keeps two addresses for each add-on: **CamWall reaches it at**, for CamWall's own calls, and **Viewers
open**, for browsers. Usually they are the same. They differ when browsers can't use the address CamWall uses:

- **Docker bridge network**: CamWall may reach the add-on by its container name (`http://camwall-nvr:8089`), which
  browsers can't resolve. Set Viewers open to the host's address and the published port, for example
  `http://<host address>:18089`.
- **Port forward (NAT)**: set Viewers open to the outside address and port.
- **Reverse proxy**: set Viewers open to the proxy's address, for example `https://nvr.example.org/`.

Change it in **Settings > Add-ons > Edit > Viewers open**. Or set `"viewerUrl"` in the add-on's `config.json`
before pairing, and the add-on offers it when it pairs. With host networking (the usual Docker setup) nothing
needs changing.

The code never crosses the network. The two installs use it to agree on a shared secret (ECDH, confirmed with the
code). Every later call between them is signed with that secret (HMAC-SHA256). Each call carries a timestamp, and
CamWall refuses old or replayed calls. Secrets are stored encrypted with the same key as camera passwords
(`data/secret.key`).

The Add-ons tab lists each paired add-on with these details:

- the address CamWall uses for it
- **Viewers open**, the address browsers use for Recordings links (change it when browsers reach the add-on by
  another address)
- when CamWall last heard from it, and whether it is reachable
- the relays it offers
- how far its clock differs from this computer's

**Unpair** removes the add-on. Pairing it again needs a new code. **Check and re-introduce** contacts every add-on
now and introduces them to each other again.

**Introductions.** When both add-ons are paired, CamWall sends each one the other's address and a secret for the
pair. The secret is derived from a key that only CamWall holds, so both sides get the same one. The NVR and the AI
can then call each other directly. When you unpair one, the other forgets it at the next check, which happens
every 60 seconds.

## Starting the add-ons with CamWall

When CamWall starts, it starts CamWall NVR and CamWall AI if they are installed on **the same computer** and aren't
running yet, so one start brings up all three. This works from the very first start, before anything is paired:
starting an add-on doesn't pair it (pair it in **Settings > Add-ons** as usual; **Pair now** is one click for an
add-on on this computer). About 5 seconds after it starts, CamWall checks each add-on and writes what it did to its
log (`data/camwall.log`, lines starting with `add-ons:`) and to **Settings > Add-ons > Start add-ons with CamWall**.

**What counts as installed on this computer**, first match wins:

1. `"addonPrograms"` in CamWall's `config.json`, for a copy the next two rules don't find (another folder, or its own
   `--home`):

   ```json
   "addonPrograms": {
     "nvr": { "program": "D:/CamWall NVR/CamWallNVR.exe", "home": "D:/camwall-data/nvr" },
     "ai": "D:/CamWall AI"
   }
   ```

   A folder means the add-on's program in it; `home` is passed as `--home` (left out, the add-on picks its home as
   when you start it yourself).
2. The add-on's service, as its installer sets it up:

   | System | CamWall NVR | CamWall AI |
   |---|---|---|
   | Windows | service `CamWallNVR` | service `CamWallAi` |
   | Linux | systemd unit `camwall-nvr.service` | systemd unit `camwall-ai.service` |
   | macOS | launchd daemon `org.camwall.nvr` | launchd daemon `org.camwall.ai` |

3. A copy of the program next to CamWall: in CamWall's own folder, or in a folder beside it named `CamWall NVR`,
   `CamWallNVR`, `camwall-nvr` or `nvr` (`CamWall AI`, `CamWallAI`, `camwall-ai` or `ai`), as when portable copies
   are unpacked side by side.

**Never a second copy.** Nothing is started while a program named `CamWallNVR` / `CamWallAI` runs on this computer
(including one in a container with host networking), while the add-on answers on `127.0.0.1` at its usual port or a
fallback (8089, 8099, 8109, 8119; 8090...), at the port of a paired copy on this computer, or at the port in its own
`config.json` and `data/ports.json` (when CamWall may read them), or while its service is running or starting. The
add-ons also refuse to run twice on one data folder.

**How it is started:**

- **A service** is started as that service (`sc start` on Windows, `systemctl start` on Linux). The add-on services
  don't start with the computer by default, so a Windows service with the startup type **Manual** and a systemd unit
  that isn't enabled are started like any other. Only a service turned off on purpose is left alone, and the report
  says how to undo it: on Windows the startup type **Disabled**, on Linux a **masked** unit
  (`sudo systemctl unmask camwall-nvr.service`). The installers give CamWall's service just the right to start the
  add-on services: on Windows the NVR and AI installers let `NT SERVICE\CamWall` query and start their service
  (nothing else); on Linux the CamWall package's `/etc/sudoers.d/camwall` lets the `camwall` account run
  `systemctl start camwall-nvr.service` and `camwall-ai.service`. A CamWall started by hand by a user who isn't an
  administrator can't start services: the log says so. So with CamWall set to start with the computer and this
  option on, the add-ons start too; to have them start at boot on their own as well, see
  [Starting with the computer](#starting-with-the-computer).
- **macOS:** launchd keeps the add-on daemons running (`RunAtLoad`, `KeepAlive`), and only root can start one, so
  CamWall doesn't; if one isn't running, the log gives the command, for example
  `sudo launchctl bootstrap system /Library/LaunchDaemons/org.camwall.nvr.plist`.
- **A program** (a portable copy, or `addonPrograms`) is started as if you had started it yourself, with its own
  folder as the working folder. On Windows it gets its own console window, minimized: close that window to stop the
  add-on. On Linux and macOS it runs in its own session (`setsid`, else `nohup`), with its output discarded; the
  add-ons keep their own log in `data/`. It keeps running when CamWall stops. Programs are started only when CamWall
  itself runs as a program: a CamWall service starts add-on services, not programs (they would run under CamWall's
  service account, without a desktop).

**Add-ons on other computers** are never started. If CamWall is paired with an add-on of one kind on another computer
and with none of that kind on this one, a copy installed here is left alone too (it isn't the one in use).

**Turning it off:** clear **Start the add-ons installed on this computer when CamWall starts** in **Settings >
Add-ons**, or set `"launchAddons": false` in `config.json` (the Settings switch, once used, takes precedence; it is
kept in `data/settings.json`). **Check now** runs the check again without restarting CamWall. Turning the option on
and **Check now** wait for the check (up to about 20 seconds) and show its result; while an add-on is still starting
the list shows "starting it..." for that add-on and fills in by itself when it is done. It never shows an earlier
check's result as the new one.

In Docker, CamWall sees only its own container, so it never starts anything there: start the add-on containers with
their compose files. The report says "CamWall runs in a container, and add-ons are not started from inside a
container", or "already running (it answers on port 8089)" when the add-on already answers on its usual port on this
computer (an add-on on the host, with host networking), rather than "not installed". The same "already running"
applies outside containers to an add-on CamWall can't find but that answers on its usual port (8089, 8090) or at the
port of a paired copy on this computer.

## Starting with the computer

By default neither CamWall nor the add-ons start when the computer starts (Windows: startup type Manual; Linux: the
units aren't enabled); the installers start them once, right after installing. **Settings > Add-ons > Start when
this computer starts** shows, for CamWall and each add-on service on this computer, whether it starts with the
computer, and turns that on or off (it neither starts nor stops anything):

- **Windows:** on is **Automatic (Delayed Start)**, off is **Manual**; a service set to **Disabled** is shown and
  left alone. The change is made by the **CamWall Startup Helper** scheduled task (installed by CamWall's installer,
  runs as SYSTEM, can only switch the services CamWall, CamWallNVR and CamWallAi between those two), because
  CamWall's own service account has no right to change a service. The installers have the same choice as a box,
  unchecked by default: **Start CamWall when Windows starts** (and **Start CamWall NVR / AI when Windows starts**).
- **Linux:** on is `systemctl enable`, off `systemctl disable`, run through `sudo` with the exact commands
  `/etc/sudoers.d/camwall` allows. A masked unit is shown and left alone. By hand:
  `sudo systemctl enable camwall camwall-nvr camwall-ai`.
- **Not offered** (the box explains why): a portable copy or CamWall started by hand (not a service: it starts when
  you start it), a container (its restart policy decides), and macOS (the launchd daemons start with the Mac; see
  [Installing on macOS](install-macos.md)).

Upgrades keep the setting on Windows and Linux.

## Web ports

| Program | Usual port | Where to change it |
|---|---|---|
| CamWall | 8088 | Settings > Network > Port |
| CamWall NVR | 8089 | Status tab > Web port (admins) |
| CamWall AI | 8090 | Overview, under Pairing > Web port (admins) |

A changed port takes effect after a restart; the add-ons' screens offer a **Restart now** button. A Windows service,
the systemd unit or the run script starts the program again; a program started by hand must be started again by hand.
The add-ons keep the port in their `config.json` (`"port"`).

**When another program holds the port.** At start, each program checks its port. If something else holds it, the
program runs on the next free port 10 above it (8088 -> 8098, 8089 -> 8099, 8090 -> 8100, then +20, +30... up to
+200) and its settings screen says so. That includes another copy of the same program, for example a .deb install
next to a container with host networking: the log says "port 8089 is used by another CamWall NVR" and moves on. If
the port is taken in the moment between the check and the start, the next one is tried. Two copies never run on one
data folder: the second one stops with "already runs with the data folder ...".

**The others follow.** When a program's port changes:
- An add-on tells CamWall its new port, and CamWall tells the other add-ons in its next introduction.
- CamWall tells each add-on its new port in its introductions.
- If both moved while they couldn't reach each other, each one looks for the other on the ports it ran on before and
  on the usual ports and their fallbacks, every 5 minutes. A signed answer proves it found the right one.

An address is moved only when its port is one the program ran on, so a hand-set address (a proxy or a port forward)
is left alone.

**Firewall.** On Windows, the add-ons' firewall rules are tied to the program, not to a port, so a new port works on
the LAN at once. CamWall's own rule follows its Network settings (the network helper updates it). On Linux and macOS,
use ports 1024 and above. With Docker, change the published port in the compose file as well.

## What the add-ons get from CamWall

| Data | When | Sent across a routed link (for example an AREDN RF hop)? |
|---|---|---|
| Camera list: names, addresses, streams (`rtsp`, `role`, `encoding`, `width`, `height`), Record settings (`record`, `recordStream`, `recordMainWhen`, `recordAudio`) and time zone | `GET /api/svc/cameras?since=<version>`; the version changes on every camera change. The NVR changes Record settings, `recordAudio` included, with `POST /api/svc/camera-record` | yes, **without** camera logins (`loginsWithheld: true`) unless the admin allows it for that add-on |
| Account copy: user names, roles, add-on permissions and salted PBKDF2 password hashes | `GET /api/svc/accounts` | **never**: only to add-ons on this computer or its LAN |
| Camera clock offset log | `GET /api/svc/clock-offsets?since=` | yes |
| The other add-ons (introductions) | `GET /api/svc/peers` | no, unless `introduceAcrossRoutedLinks` is set in config.json |
| Sign-on tokens for a user (5 minutes) | `GET /api/svc/token?user=&for=` | yes (signed, short-lived, no password) |
| Camera relays | `GET /api/svc/relays` (see below) | no, unless the admin allows it for that add-on |

"LAN" means loopback, or an address on one of this computer's own networks with a prefix of /16 or longer (IPv6:
/48 or longer). An AREDN mesh address reached through the node, such as 10.x across RF, does not count.

FCC Part 97 forbids encryption on amateur radio links, so nothing that crosses RF can be hidden. CamWall keeps
secrets off routed links instead. The add-on edit form has the option **Send camera logins and relays to it across
a routed link**. Turn it on only when the add-on must reach the cameras itself across RF. The logins then travel
in clear text, as RTSP logins already do.

## What CamWall gets from the add-ons

- **Events** (`POST /api/svc/events`). A tile shows a badge with the icon, label and age for 24 hours. **High**
  events also show a banner to users with *view recordings*, with **Show**, **Recording** and **Dismiss** buttons.
  Every event also goes to the wall's [Alerts sidebar](#alerts-sidebar). CamWall keeps events in memory only.
- **Camera clock readings** (`POST /api/svc/clock`, from the NVR only). See the clock keeper section below.

## Alerts sidebar

The wall has an **Alerts** sidebar on the right. Open it with the **Alerts** tab on the right edge, which shows the
number of unread alerts. It lists every event CamWall AI and the NVR reported in the last 24 hours, newest first, including minor ones such as
a single person running, which get no tile badge or banner. Each
row shows:

- the severity, with a colour: High red, Medium amber, Low grey
- what was detected (the event's label, such as *Fallen person* or *Motion*), and its description if there is one
- the time (HH:MM:SS) and how long ago
- the camera, with a small picture copied from its tile (no extra download)
- which add-on reported it (AI or NVR)

Click a row to highlight the camera's tile and open it full screen. With an NVR paired, users with *view recordings*
also get **Recording**, which opens the NVR at the time of the alert. Filter by severity (All, Medium and High, High
only) and by camera. **Mark all seen** clears the unread count. The **x** on a row hides it in this browser only.
The browser remembers the filters, whether the sidebar is open, and what was hidden or seen. On screens narrower than
900 px the sidebar covers the wall instead of narrowing it. The High banner has a **Show in alerts** link that opens
the sidebar on that alert.

Every signed-in wall user sees the sidebar. Face watch matches (events flagged `faceMatch`) never appear there:
they go only to users with *face search*, as before.

CamWall keeps the list in memory: 24 hours, 500 alerts at most. An event is identified by the add-on that sent it and
its `id`. If the add-on sends the same `id` again, the new copy replaces the old one. Events without an `id` are
never merged. Browsers get the list over the live feed they already use for pictures: `/api/feed?as=<cursor>` sends
`"A <length>\n"` + `{ nowMs, seq, alerts }` with everything changed after the cursor, then each change. Scripts
can use `GET /api/alerts?since=<seq>` (signed-in), which returns the same JSON. Each alert is
`{ id, seq, camera, cameraName, label, severity, utc, text, icon, source ("ai"|"nvr"), eventId }`.

## Permissions

Settings > Users has five add-on permissions. Admins always have all five. CamWall copies them to the add-ons and
puts them in sign-on tokens.

| Permission | Allows |
|---|---|
| `view_recordings` | Recordings links on the wall, the High-event banner, and playback in the NVR |
| `export_clips` | exporting clips from the NVR |
| `face_search` | face search in CamWall AI, and the live [face watch](face-watch.md): starting watches, and seeing their alerts |
| `manage_deployments` | changing what CamWall AI watches |
| `manage_analysis` | changing CamWall AI's analysis settings |

## Recordings links

With an NVR paired, users with *view recordings* get **Recordings** in three places:

- the tile's menu
- the full-screen view
- links of the form `/?cam=<id>`

Each one opens `<viewer address>/open?t=<token>&cam=<id>&utc=<ms>` in a new tab. The token is good for 5 minutes
and for one use. It signs the user in to the NVR and carries their permissions. The event badge and banner open
the recording at the event's time.

Users can also sign in on an add-on's own page with their CamWall name and password. The add-on checks them
against its account copy, so this works only where the copy exists (an add-on on CamWall's computer or LAN), and only
from the add-on's own computer or LAN: from across a radio link, people open the add-on through CamWall's links, so no
password crosses the link. After
5 wrong passwords, that name is locked for 2 minutes. A password change or role change in CamWall reaches the add-on
within a minute, and ends sessions signed in with the old password.

## Recording settings

With an NVR paired, the camera editor in Settings > Cameras has these options:

- **Record with NVR**
- **Stream**:
  - *Sub-stream* (the default; the camera's own SD card keeps the main stream)
  - *Main stream*
  - *Main and sub*
  - *SD card only*, where the NVR only indexes the camera's card
- **Live video through the NVR**: every view of this camera (wall and full screen) comes from the NVR's relay,
  whichever stream the NVR records, so the camera's stream crosses the radio link once (see below).

## Clock keeper

While the NVR is reachable, the NVR keeps camera clocks, because its clock stamps the recordings. CamWall then:

- stops checking and setting camera clocks
- shows the NVR's readings in its Clock column
- disables **Check clocks** and **Sync clocks**

The NVR sets a camera's clock only while CamWall's **Keep camera clocks right** (sent with the camera list), the
NVR's own `clockSync` in its config.json (default true: follow CamWall) and the camera's setting are all on, and
the NVR's own time is known good right now ([time](time.md#automatic-sync)). CamWall's Settings > Time shows what
the NVR reports, for example "NVR: Camera clocks not set: off in CamWall".

If CamWall has not heard from the NVR for 15 minutes, CamWall takes the job back and logs the handoff.

## Live video through relays

A **relay** is a URL that streams one camera without the camera's login. Relay URLs carry a short-lived signed
token.

**From the NVR.** Every 60 seconds CamWall reads `GET <nvr>/api/svc/relays`:

```
{ ok, relays:[{ cameraId, stream ("Main"|"Sub"|"Third"), variant ("source"|"av1"|"hevc"|"h264"),
                codec, url, width?, height?, kbps? }] }
```

Which views use the NVR's relay:

- **A camera the NVR records**: a view uses the relay only when the NVR relays the stream that view wants (the
  same role, or the same picture size). With the default *Sub-stream* recording, the wall (Sub) comes from the
  NVR, and full screen (Main) reads the camera's own main stream. If an add-on already reads that stream through
  CamWall, full screen shares that connection instead of opening another one.
- **A camera set to Live video through the NVR** (the admin's choice, for a camera across a radio link): every
  view comes from the NVR's relay, the wanted stream if the NVR has it, otherwise the stream it records. Full
  screen then shows the recorded stream, Sub by default.

From the relays it may use, CamWall picks the source in this order:

1. If the NVR already encodes a variant that this viewer's browser decodes, at the viewer's tier, CamWall passes it
   through without encoding.
2. Otherwise CamWall encodes from the NVR's `source` relay.
3. If the NVR has no relay for that stream, CamWall reads the camera directly.

Some hubs and NVRs allow only a few main streams at a time (a Reolink hub answers `503 Exceed the number of main
streams`). When the camera refuses the main stream like that, full screen shows the sub stream for the next 10
minutes, on every channel of that device; the log says so, and so does the line under the full-screen picture
(and the tile's tooltip). Other hubs (the Reolink Home Hub) accept every main stream and then stall all of them, so
on a multi-channel device a main stream that sends nothing for 15 s counts the same way. CamWall also opens at most
**Main streams CamWall may open at once** main streams per device (1 by default for a hub or NVR, no limit for a
single camera; camera's Edit page); a full-screen view past it shows the sub stream with the note "main stream
limit for this hub: 1 in use". CamWall's relays of Main to add-ons count toward that number but are never refused;
see [Cameras: NVRs and hubs with channels](cameras.md#nvrs-and-hubs-with-channels).

**From CamWall.** Add-ons that want CamWall's camera connection instead of their own call
`GET <camwall>/api/svc/relays`. The answer has the same shape, with variant `source` only:

- The `source` variant is the camera's own stream with no re-encoding. It is fragmented MP4 for H.264/H.265
  cameras and multipart JPEG for the others.
- The URL is `/api/relay/<camera>/<stream>?t=<token>`. The token is signed with the add-on's pairing secret, names
  the camera, the stream and the add-on, and is valid for 5 minutes. To renew, call the list again. A stream that
  is already open keeps running.
- While an add-on pulls a relay, CamWall keeps that camera connection open and shares it with CamWall's own
  viewers.
- CamWall answers only paired add-ons, and only on a LAN, unless the routed-link option above is on.
- URLs never contain camera logins.

## AI overlays

With CamWall AI paired and reachable, viewers can turn on **AI overlays** in the wall header. The setting is off by
default and saved per browser. Overlays draw CamWall AI's boxes, labels, zones and alerts over the live picture.

- CamWall holds **one** subscription per camera that anyone is watching with overlays on:
  `GET <ai>/api/svc/detections?cams=<id>`, signed, as server-sent events. Each message is:
  ```
  { cameraId, utcMs, w, h, tracks:[{ id, label, score, box:[x,y,w,h] (0-1), zone, speedBhs }],
    alerts:[{ alert, severity, trackIds, zone }] }
  ```
  CamWall converts `utcMs` to its own clock and passes each message to every viewer over the live feed it already
  uses for pictures and video. The subscription closes 10 seconds after the last viewer leaves.
- Zones come from `GET <ai>/api/svc/zones?cam=<id>` (`{ zones:[{ name, kind ("zone"|"line"|"door"), points }] }`).
  CamWall reads them again every 5 minutes.
- The browser draws on a canvas over the picture, for the moment the picture on screen was taken. CamWall AI stamps
  each analysed frame with when its packets came off the network (ffmpeg's `-debug_ts` packet times, so decoder and
  filter delays don't count), and CamWall tells the browser the same for its video: each video record carries the
  UTC of the video's media time 0, each picture record when the picture arrived. Between two analysed frames each
  box is moved in proportion; boxes more than 0.6 s older than the picture aren't drawn.
- Admins can trim the timing per camera (**Overlay timing trim**, -2000 to 2000 ms, default 0) if a camera's boxes
  still trail (negative) or lead (positive) moving people.
- Mesh viewers get at most 2 updates a second.
- Admins can turn overlays off for one camera in its editor: **Allow CamWall AI overlays on this camera**.
