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
