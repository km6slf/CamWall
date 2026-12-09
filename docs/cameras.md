# Adding cameras

**Settings > Find cameras** has three ways to add a camera, like Blue Iris's find/inspect:

- **Inspect a camera**: enter an address (and a login, or let CamWall try the saved **Camera logins** in order).
  CamWall checks the usual camera ports, then:
  1. **ONVIF** (most IP cameras): every stream with its size and codec, snapshots, RTSP addresses, PTZ and the
     camera clock.
  2. Without ONVIF, **common snapshot addresses** (Hikvision, Dahua, Axis, Reolink and others).
  3. Then, still without ONVIF, the **make and model templates' RTSP paths** (below) on every port that answers
     RTSP, the most likely brand first. The first that works is used, with its sub-stream if that works too.
  The result lists what was found; **Add to wall** adds it.
- **Scan the network**: checks a range (up to 1,024 addresses) for camera ports and ONVIF discovery, and shows
  each device's guessed make where what it says about itself (web server, login realm, page title, RTSP banner,
  ONVIF model, host name) or its ports point to one. **Inspect** takes it from there.
- **Add by URL**: for cameras without ONVIF. Any mix of:
  - **RTSP main stream** and optional **sub-stream** (`rtsp://` or `rtsps://`),
  - a **snapshot URL** (returns a JPEG) and an optional **HD snapshot URL**,
  - a **live MJPEG URL**.

  Pick a **make and model** and enter the camera's address (and channel, for an NVR or DVR) and **Fill in and
  test** writes the addresses from the template and tests them with the login below (or, with no user name, no
  login and then the saved logins). Addresses the template only guessed (the sub-stream, the snapshot) are removed
  if they fail while the main one works. **Test** checks the addresses as they are; **Test and add** checks them
  again and adds the camera.

Write RTSP addresses without the login: CamWall keeps the camera's login separately (encrypted) and adds it when
it connects. A login written into an address (`rtsp://user:pass@...`) is taken out and used as the camera's login.

## NVRs and hubs with channels

An NVR, DVR or camera hub (for example the Reolink Home Hub) is one ONVIF device with several **channels**: each
channel is a physical camera with its own main and sub-stream. CamWall tells them apart by the ONVIF **video
source** each media profile belongs to, and treats each channel as its own camera:

- **Inspect** lists the channels (Channel 1, 2, ...) with their picture size and PTZ, and the streams with the
  channel they belong to. Tick the channels to add and name them (by default "<device> ch1", "ch2", ...);
  **Add selected** adds one camera per channel. A channel already on the wall shows its camera's name instead.
- **Main and Sub** are ranked within a channel only. Each channel's camera records, relays and is analysed with
  its own sub-stream, and full screen uses its own main stream.
- **PTZ** and presets use the channel's own PTZ profile; channels without PTZ have no PTZ controls. Some hubs
  (the Reolink Home Hub, for one) report PTZ on every channel, doorbells included: set **Pan/tilt controls** to
  **hide** on that camera's Edit page (Settings > Cameras) to take the controls away.
- **Empty channels**: a hub lists a slot with no camera in one of two ways, and Inspect leaves such a channel out
  ("has no camera" in the inspect log, with the reason), so the channel numbers match the cameras:
  - profiles without a picture size whose snapshot doesn't work (the Reolink hub: JPEG with no resolution);
  - on a device with several channels, profiles that are all JPEG (no H.264, H.265 or other video encoder) while
    other channels have video. The Reolink Home Hub (firmware 3.3) lists an empty slot as JPEG 896x512 and answers
    its snapshot with a placeholder picture; its own API says "device offline" for that channel.

  A single camera that only sends JPEG is never left out, and neither is a device whose channels are all JPEG.
- **Slow hubs**: listing the streams (ONVIF `GetProfiles`) can take a hub more than 25 s while other programs read
  it. Inspect waits up to 60 s ("Waiting for the device to list its streams..."), asks once more if there was no
  answer, and otherwise says "The device took too long to list its streams (over 60 s)": try again.
- **Main streams at once**: some hubs refuse another main stream (`503`), others (the Reolink Home Hub) accept
  every one and then stall all streams, other programs' (Frigate, an NVR) included. So CamWall opens at most
  **Main streams CamWall may open at once** main streams per device (camera's Edit page, under **Live video
  codec**). The default is **1** for a multi-channel device (a camera with a channel, or cameras sharing one ONVIF
  address or host:port) and **no limit** (0) for a single camera. It is one setting for the whole device: it is
  stored on each camera, and saving it on one channel saves it on all channels of that device. Empty means the
  default; 0 means no limit. Only CamWall's own main-stream reads count: full-screen views reading the camera and
  CamWall's relays of Main to add-ons (which are counted, never refused). Views from the NVR's relay don't count,
  and the wall and CamWall AI use the sub-stream. A full-screen view past the limit shows the sub-stream (from the
  NVR's relay or the camera) with the note "main stream limit for this hub: 1 in use" under the picture. A main
  stream of a multi-channel device that stops sending (no data for 15 s) counts like a `503`: that device's views
  use the sub-stream for 10 minutes. Raising the limit lets CamWall take more of the device's capacity, which can
  slow other programs that read the same hub or NVR (Frigate, another NVR): on a Reolink hub, 2 slowed Frigate's
  main streams to 5.5-8 fps and made it restart them. Raise it only if nothing else reads the device's main streams.
- **Re-check streams** on a channel's camera takes only that channel's streams again.
- **Clock**: the channels share the device's clock, so CamWall (and the NVR, when it keeps the clocks) reads and
  sets it once per device and gives every channel the same reading. The device's clock is kept right if any of
  its channels has **Keep this camera's clock right** on.

**Cameras added before CamWall knew channels** (2.1 and the first 2.2 builds) hold every channel's streams in one camera, with
Main and Sub ranked across all of them: its "Sub" can be another channel's main stream, which the NVR then records
at main-stream size. CamWall logs a warning at start for such a camera, and its **Edit** page shows it with
**Split into channels**: CamWall checks the device again, you pick the channel this camera keeps (it keeps its
name, settings and recordings) and the ones to add as new cameras ("<name> ch2", ...; with this camera's
settings, recording off until you turn it on). Until it is split, such a camera uses its first channel's streams
once the device has been checked again. The NVR also warns on its Status page (recorders table) and in its log
when a camera's "Sub" is 1280×720 or more while a smaller stream exists and the camera has many streams.

## RTSP-only cameras

A camera that offers only RTSP video (no snapshot, no MJPEG) works like any other:

- **Wall pictures** come from the video through ffmpeg: a frame every 10 seconds while nobody watches it, and a
  steady 5 pictures a second (10 full screen) while someone does on **Fast** or **Live**. On **Mesh-friendly** it
  takes a single frame at the mesh intervals instead. The wall tile uses the smallest stream, full screen the
  largest. If an add-on already reads the stream through CamWall's relay, the pictures come from that.
- **Live video** in the browser from the camera's H.264/H.265 stream, as for ONVIF cameras (speed **Live**, the
  default for RTSP-only cameras).
- **Recording** by CamWall NVR and **analysis** by CamWall AI: both read `streams[].rtsp` (with its `role`,
  `encoding`, `width` and `height`) from the camera list.
- **Save snapshot** grabs a full-size frame from the main stream.

ffmpeg is needed (the installers offer it). Without it CamWall refuses to add a camera that has RTSP only.

Testing an RTSP address sends RTSP `DESCRIBE` (quick: tells a wrong path, 404, from a wrong login, 401) and then
takes one frame with ffmpeg, which gives the codec and size recorded in the camera's stream list.

**Changing the addresses later**: Settings > Cameras > Edit > **Video streams (RTSP)**. Enter the main and
sub-stream addresses (empty removes one) and press **Test and save streams**. Both are tested with the camera's
login (or the user and new password typed above them) and nothing changes unless they work. On a camera whose
pictures come from RTSP, the wall and full-screen streams are chosen again; on a camera with snapshots or MJPEG,
the pictures stay as they are and only the video addresses change.

## Make and model templates

The templates are in `www/camera-templates.json` next to the program (edit it to add your own; CamWall rereads
it when it changes). Each brand has model families with:

| Field | Meaning |
|---|---|
| `main`, `sub` | RTSP paths of the main and sub-stream (`{ch}` = channel, `{ch2}` = two-digit channel, `{ch-1}` = channel from 0) |
| `snapshot` | HTTP path of a JPEG snapshot |
| `rtspPort`, `httpPort` | default ports (`httpPort` 0: no web snapshot) |
| `unsure` | fields that are common for the brand but not confirmed by the maker's documentation |
| `notes` | what to turn on in the camera first, and other hints |
| `match` (brand) | pattern for what the device says about itself, for the scan's brand guess |
| `ports` (brand) | ports typical of the brand, a weaker hint (only with RTSP open too) |

Included: Hikvision, Dahua / Amcrest / Lorex, Reolink, Axis, Uniview, Hanwha / Wisenet, Foscam, TP-Link Tapo and
VIGI, Ubiquiti UniFi Protect (RTSP share: paste the address Protect shows), Annke, Swann, Wyze (RTSP firmware),
Eufy, Bosch, Vivotek, Mobotix, generic ONVIF (use Inspect) and generic paths. Everything is tested before use, so
an `unsure` path costs only a failed test.

Several makes need RTSP turned on first: Reolink (Network > Advanced > Server settings), Tapo (a camera account in
the app), Wyze (RTSP firmware), Eufy (NAS (RTSP)), UniFi Protect (RTSP per quality). Battery cameras of these
makes usually have no RTSP at all.

## Recording audio

The camera editor's **CamWall NVR** section has **Record audio** (off by default). It is saved with the camera and
sent to the NVR in the camera list as `recordAudio`. Recording audio may need the consent of everyone recorded; in
Washington, RCW 9.73.030 generally requires all-party consent for private conversations. Check the law where the
camera is before turning it on.
