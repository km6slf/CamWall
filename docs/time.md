# Time and camera clocks

Cameras keep their own clocks, and those clocks are often wrong. A camera that sat in storage for months, has no
internet, or lost power can be off by minutes, months or years. Its date overlay and SD-card recordings then
carry the wrong time, which makes footage hard to use when someone asks "what happened at 14:32?".

CamWall 2.1 measures every camera's clock, logs how far off it is, and sets it right. It does this only from a
time it trusts.

## CamWall's own time

CamWall needs to know the right time before it sets any camera. It uses, in order:

1. **Internet time** (off by default). With **Check this computer's clock against internet time** turned on in
   **Settings > Time**, CamWall asks a public time server (`pool.ntp.org`, then `time.cloudflare.com`, or servers
   you choose) for the time every 30 minutes. If this computer's clock is more than a second off, CamWall corrects
   for the difference in everything it does; the computer's own clock isn't changed. It's off by default so that
   CamWall contacts nothing on the internet unless you choose; most computers already sync their clock (source 2).
2. **The operating system's time sync.** On Windows, Windows Time synced within the last 48 hours; on Linux,
   the kernel reports the clock as synchronized (`adjtimex`: set by chrony, systemd-timesyncd or ntpd, with a
   maximum error under 1.5 s), or `timedatectl` does. The kernel check also works in Docker, where it reads the
   host's sync state. A virtual machine's clocksource (`kvm-clock`, Hyper-V) is not a sync by itself. A computer
   that was online yesterday is still trusted for showing and stamping time at today's event (but see
   **Automatic sync** below for setting cameras).
3. **An admin's confirmation.** With no internet and no recent sync, admins see **"Is this time correct?"** on the
   wall and in Settings. Check it against a phone:
   - **Yes, it's correct**: CamWall uses its current time.
   - **Use this device's time**: CamWall takes the time from the phone or PC you're using and corrects for the
     difference.

   A confirmation lasts until CamWall restarts, unless internet time becomes available first.

Until one of these applies, CamWall reads camera clocks and shows how far off they are, but doesn't set them.
**Settings > Time** shows the current source and when it was last confirmed.

### Time without the internet: a USB GPS receiver

For deployments that are always offline, a USB GPS receiver gives the computer accurate time, and CamWall then
trusts it through the operating system (source 2):

- **Linux** (including Raspberry Pi): install `gpsd` and `chrony`, add `refclock SHM 0 refid GPS` to
  `/etc/chrony/chrony.conf`, and restart chrony. `timedatectl` then reports the clock as synchronized once the
  receiver has a fix. A receiver with a PPS output is accurate to microseconds; without one, to about 100 ms.
- **Windows**: use a GPS time tool that sets the system clock, such as NMEATime2, and set it to run as
  a service.

The receiver needs a view of the sky. Indoors, place it near a window.

## Camera clocks

Every 10 minutes, after a camera comes back online, and when **Check clocks** is pressed, CamWall reads each
camera's clock:

| Camera | How CamWall reads the clock | Can CamWall set it? |
|---|---|---|
| ONVIF (most IP cameras) | `GetSystemDateAndTime` (UTC) | Yes: `SetSystemDateAndTime` |
| Hikvision without ONVIF | ISAPI `/ISAPI/System/time` | Yes |
| Dahua and Amcrest without ONVIF | `/cgi-bin/global.cgi?action=getCurrentTime`; assumes the camera uses this computer's time zone | Yes |
| Other cameras with an RTSP address | RTCP sender reports in the video stream | No: read only |
| Anything else | Enter what its overlay shows (below) | No |

Reolink cameras should have ONVIF turned on (Reolink app or web page: Network > Advanced > Port settings).

ONVIF reports the time in whole seconds, so an ONVIF reading is good to about half a second: CamWall says "about",
for example "on time (about +1.4 s)".

Channels of one hub or NVR (cameras sharing one ONVIF address, host:port) share one clock. It is read and set once
per device, and the other channels show that reading with "(the device's clock, read on garage)", naming the channel
it was read on. While the NVR keeps the clocks it reads only the cameras it records; a channel it doesn't record
shows the device's reading from a channel it does.

**Offset** is the camera's UTC time minus CamWall's. Gaps of months or years work the same as seconds. A wrong
time zone or daylight-saving setting on the camera doesn't matter, because CamWall compares UTC times.

### Automatic sync

When **Keep camera clocks right** is on (the default) and a camera is more than **2 seconds** off, CamWall sets
the camera's clock to CamWall's time, in UTC, keeping the camera's own time zone. It then reads the clock again to
confirm. CamWall times the request to the start of a second, so the camera ends up within about a tenth of a second.

**Automatic sync sets a camera only from a time source that is known good right now.** Before each pass (every
10 minutes, and the source is re-checked every minute) CamWall, or the NVR while it keeps the clocks, needs one of:

| Source | Counts when |
|---|---|
| Internet time check (CamWall) | answered within the last 90 minutes |
| Linux time sync | the kernel says synced (`STA_UNSYNC` clear) with a maximum error under 1.5 s; in Docker this is the host's sync |
| Windows Time | last successful sync within 12 hours and root dispersion under 2 s (`w32tm /query /status`) |
| GPS (NVR) | the NVR's GPS receiver has a fix and agrees with the computer's clock |
| An admin's confirmation (CamWall, Settings > Time) | within the last 4 hours (a confirmation can't notice drift) |
| A deployment's time confirmation (NVR preflight) | in the running deployment, within the last 4 hours |

Without one, camera clocks are still read, logged and shown, but not set. Settings > Time (and the NVR's status
page) says why, for example "Camera clocks not set: this computer's time isn't confirmed (the last time sync was
3 days ago (Windows Time))". The change between "set" and "not set" is logged once, not at every pass. Windows
syncs only once a week by default; for automatic sync on Windows, turn on the internet time check or make Windows
Time sync more often. **Sync clocks** and a camera's **Sync** button stay a manual choice: they need CamWall's time
to be trusted (sources 1-3 above), not this stricter rule.

While a paired NVR keeps the clocks (see [add-ons](addons.md#clock-keeper)), it sets a clock only when CamWall's
**Keep camera clocks right**, the NVR's own `clockSync` (config.json, default on: follow CamWall) and the camera's
own setting all allow it, and the rule above holds on the NVR's computer.

- To leave one camera alone, open its **Edit** panel, then **Camera clock**, and clear **Keep this camera's clock right**.
- **Sync clocks** (Settings > Cameras) or a camera's **Sync** button sets cameras now, even those with automatic
  sync turned off.
- Cameras with clocks months off often refuse ONVIF logins, because the login carries a timestamp they reject.
  CamWall reads the camera's clock first and stamps its logins with the camera's time, so these cameras can be
  added and fixed.

### Time server

With **Time server** on (Settings > Time), cameras can keep their own time between CamWall's checks:

- On **Linux, macOS and Docker**, CamWall answers time requests (SNTP) on **UDP port 123** from the allowed
  networks (Settings > Network).
- On **Windows**, Windows Time already uses port 123. The CamWall network helper turns on Windows Time's own time
  server instead and adds the firewall rule **CamWall time server**. Turning the option off restores the previous
  Windows Time settings.

When CamWall sets an ONVIF camera's clock, it also points the camera at this computer (`SetNTP`) and switches it to
NTP. A camera that still drifts more than 2 seconds after that is set directly from then on. While CamWall's time is
unconfirmed, the server answers "not synchronized" (stratum 16), and cameras ignore it.

On Linux and macOS, if another time server (chrony with `allow`, or ntpd) already uses port 123, CamWall reports
that, and cameras can use that server instead.

### Hiding the date overlay

If a camera's clock can't be fixed, a wrong date on every picture causes confusion. In the camera's **Edit**
panel, open **Camera clock** and tick **Hide the date and time the camera writes on its picture**. This removes the
camera's date and time text overlays over ONVIF and keeps a copy; clearing the box puts them back. Cameras without
ONVIF overlay support need their own web page for this.

### Entering a reading by hand

For a camera CamWall can't read, open its **Edit** panel, then **Camera clock**, enter the date and time its
picture shows right now, and click **Save reading**. CamWall records the offset with method `manual`. Both
times come from your device, so its own clock error cancels out.

## The offset log

Every reading is added to `data/clock-offsets.jsonl`, one JSON object per line:

```json
{"camera":"gate","at":"2026-12-06T20:40:57.517Z","event":"sync","offsetMs":-15,"method":"onvif",
 "tz":"PST8PDT,M3.2.0,M11.1.0","hostTime":"internet","previousOffsetMs":-10627199501,"how":"ONVIF","verified":true}
```

| Field | Meaning |
|---|---|
| `event` | `measure` (a regular reading), `step` (the clock jumped without CamWall: power loss, battery reset, set by hand), `sync` (CamWall set it), `sync-failed`, `manual` |
| `offsetMs` | camera UTC minus CamWall UTC, in milliseconds |
| `previousOffsetMs` | before a `step` or `sync` |
| `method` | `onvif`, `onvif-local` (the camera only gave local time and a POSIX time zone), `hikvision`, `dahua`, `rtcp`, `manual` |
| `hostTime` | the source CamWall's own time came from at that moment |

Between two readings, the offset changes only by slow drift. A `step` or `sync` starts a new interval. Footage
from a camera's SD card can therefore be corrected afterwards: real time = camera time minus the offset at that
moment. The CamWall NVR uses this log to correct imported recordings. The file starts a new part (`.1`) at 50 MB.

**Settings > Time > Clock changes** lists recent syncs, jumps and readings entered by hand.
