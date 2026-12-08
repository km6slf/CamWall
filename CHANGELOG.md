# Changelog

## 2.2.0

Add-ons: CamWall NVR and CamWall AI ([docs/addons.md](docs/addons.md)).

- **CamWall AI: search** ([docs/search.md](docs/search.md)), on the AI's new Search page (also opened from the NVR with
  `/search.html?deployment=<id>&camera=<id>`), for users with *view recordings*:
  - 2-3 JPEG crops per tracked person or vehicle (at most 8 a frame and camera, fewer when the detector is overloaded),
    never from mask or door zones, each with a SigLIP embedding (Apache-2.0, int8 ONNX) and clothing attributes
    (upper and lower colour, hat, bag) from colour histograms (body regions from the pose when there is one) and
    zero-shot SigLIP prompts.
  - Text and attribute search: time words ("yesterday after 2pm", "last 30 minutes"), camera and zone names, colours,
    garments, hat and bag are understood; the rest ranks by SigLIP similarity. Results are grouped by track: the best
    crop, camera, time and a link to the clip on the NVR. Attribute chips, camera, deployment and time pickers.
  - **Find this person everywhere**: a timeline of possible sightings across the deployment's cameras, only where the
    NVR deployment allows re-identification. Re-identification model: Intel Open Model Zoo
    person-reidentification-retail-0277 (Apache-2.0 by Intel's designation; Intel does not disclose its training
    data), converted from OpenVINO IR to ONNX by `tools/get-models`; pluggable (`"reidModel"`).
  - **Face search in recordings**, for users with *face search* (never viewers): while a deployment has face search on,
    up to 3 faces per track (YuNet + SFace quality gate) are stored encrypted. Face profiles hold one or more photos of a
    person (only embeddings and thumbnails are kept, deleted after 48 hours); the best score across a profile's photos
    counts and each result says which photo matched. **Single lookup** (separate possible sightings) and **Tracking
    search** (timeline). Washington (RCW 43.386) deployments: tracking needs the deployment's tracking mode and a basis
    (warrant, exigent circumstances, court order) with a reference, and is refused for a government deployment with no
    recorded basis. Other jurisdictions: both modes once the admin has acknowledged on the NVR that local law may
    prohibit face recognition, always with a warning. Every search, refusal, mode change and opened result is audited
    here and on the NVR.
  - Retention: without an NVR, crops, tracks and faces are kept 24 hours; with one, until the NVR's
    `POST /api/svc/retention` deletes them with the recordings (backstop `searchKeepDays`, 31).
  - Contracts with the NVR: `GET /api/svc/deployment-policy` (called by the AI, cached a minute), `POST
    /api/svc/retention` (served by the AI), `POST /api/svc/audit` (one entry per call).
- **Face watch**: a watch can hold more photos of the same person (`POST /api/svc/watch/<id>/photo`, up to 10); matches
  take the best score across them and alerts say which photo matched.

- **Face watch** ("Watch for a person", [docs/face-watch.md](docs/face-watch.md)), for users with *face search*:
  - Start a watch from a photo, or from a face picked out of a camera's picture, with a label, purpose and basis.
    CamWall passes the photo to CamWall AI and doesn't keep it.
  - CamWall AI checks the photo (one face, at least 64 px, roughly frontal, sharp) and keeps only the encrypted SFace
    embedding and a thumbnail.
  - A deployment run for a government agency (the NVR deployment's flag, or the AI's site setting, default yes)
    refuses a watch without a basis, and refuses consent as a basis.
  - While a watch is active, the face watch cameras' main streams are checked at 2 fps, inside tracked people only.
  - Possible matches show in a banner with a sound, to face search users only: both pictures, the score, the camera
    and a link to the live tile. Operators mark each one Confirmed or Not this person.
  - Watches end after 12 hours (an admin can renew once), when ended or found, or with the NVR deployment. The face
    data is then deleted.
  - Every step goes to the AI's audit log and the NVR's.
  - The match threshold (default 0.45) is an admin setting.
- **CamWall AI**: YuNet and SFace face models (OpenCV Zoo; MIT and Apache-2.0) are fetched by `tools/get-models`
  with SHA-256 checks. They run on ONNX Runtime (CPU).
- **CamWall AI: language model** ([docs/ai.md](docs/ai.md#language-model-event-descriptions-and-summaries)): short descriptions of Medium and High events and a summary every 5-60 minutes (default 15) from Strata, LM Studio, Ollama or any OpenAI-compatible server. **Find** detects servers on their default ports here and on listed computers. Cloud models (off-network servers, Ollama `:cloud` models) are refused unless an admin allows them. The NVR gets `POST /api/svc/summaries` and shows the summaries on the deployment page, and AI descriptions in its event list.
- **CamWall NVR**: `POST /api/svc/audit` (CamWall AI's audit rows) and `GET /api/svc/deployment` (the running
  deployment and its government agency flag).

- **Settings > Add-ons**: find add-ons with mDNS or by address, pair with an 8-character code, edit the address
  viewers open, unpair, and check and re-introduce. Pairing secrets are encrypted. Calls between installs are signed.
- **Service API** for add-ons: cameras (`?since=`, with a version that changes on every camera change), the
  account copy (LAN only), the clock offset log, peers, sign-on tokens, events, clock readings and relays.
- **Permissions**: *view recordings*, *export clips*, *face search*, *manage deployments* and *manage analysis*, set
  in the user editor. Admins have them all. They are copied to the add-ons and carried in sign-on tokens.
- **Record with NVR** per camera, with a choice of stream: Sub (default), Main, Both or SD card only. Shown when an
  NVR is paired.
- **Recordings** in the tile menu, the full-screen view and `/?cam=` links. Each opens the NVR at that camera and
  time, signed in, for users with *view recordings*.
- **Events** from the add-ons: a tile badge for 24 hours, and a banner for High events.
- **Alerts sidebar** on the wall: every add-on event from the last 24 hours (500 at most), newest first, with the
  severity, what was detected, the time, the camera and its picture. Click to open the camera, **Recording** opens the
  NVR at that time. Severity and camera filters, an unread count, **Mark all seen**, and per-browser dismiss. New
  alerts arrive over the live feed. Face watch matches never appear there ([docs/addons.md](docs/addons.md#alerts-sidebar)).
- **Clock keeper**: while the NVR is reachable, it keeps camera clocks and CamWall shows its readings. CamWall takes
  the job back after 15 minutes without contact.
- **Live video**:
  - Encodes once per camera, codec and tier, with the best codec this computer encodes and the browser decodes
    (AV1, then H.265, then H.264).
  - At startup an encoder test measures speed and delay. The results appear in Settings, which also has **Test
    encoders again**.
  - Encodes are spread over NVENC, Quick Sync, AMF and software. Every encoder uses low-latency settings.
  - AV1 is skipped if it adds more than 500 ms over H.264.
  - Mesh viewers get a 640x360 tier and can switch to **Full quality**.
  - A global codec choice (Auto / AV1 / H.265 / H.264 / Original) and a per-camera override.
- **Live video through the NVR**: a camera can be watched through the NVR's relay, so its stream crosses the radio
  once. CamWall copies a variant the NVR already encodes when it fits.
- **CamWall relays** (`/api/svc/relays`): add-ons can use CamWall's camera connection. The stream is passed through
  without re-encoding, with signed 5-minute URLs. LAN only by default.
- **AI overlays**: CamWall AI's boxes, zones and alerts drawn over live tiles. Viewers turn them on per browser and
  admins can turn them off per camera. CamWall holds one subscription per camera and shares it with every viewer.
  Mesh viewers get at most 2 updates a second.
- **Fix**: add-ons introduced to each other now get matching pair secrets.
- **Add-on discovery**: the NVR and CamWall AI announce themselves over mDNS (`_camwall-nvr._tcp`,
  `_camwall-ai._tcp`). **Find add-ons on this network** lists them with their version and whether they are paired.
- **Faster first sync**: an add-on pulls the camera list and accounts right after pairing and after an
  introduction, without waiting up to a minute.
- **Sign-in on the add-ons**: users can sign in to the NVR and CamWall AI directly with their CamWall name and
  password, checked against the add-on's encrypted account copy (5 failures lock that name for 2 minutes). A
  Recordings link signs in once: opening the same link again is refused.
- The camera list for add-ons carries `deviceUrl` (the ONVIF device address), so the NVR keeps clocks on cameras
  whose ONVIF service is not at the default path.
- Shared code for CamWall and both add-ons: ffmpeg discovery, ONVIF clock read and set, mDNS, and cleanup of
  ffmpeg child processes (a Windows job object, and a pid file swept at the next start on Linux and macOS), so no
  ffmpeg is left running after a crash.
- **Packaging**: installers and packages for the add-ons (`CamWallNVR-<v>-windows-x64-setup.exe`,
  `CamWallAI-<v>-windows-x64-setup.exe`, `.deb`, tarballs, Docker), built from `packaging/` with
  `-Product NVR|AI|All` or `nvr|ai|all`. See [docs/nvr.md](docs/nvr.md), [docs/ai.md](docs/ai.md) and
  [docs/building.md](docs/building.md).

## CamWall NVR 0.1.0 and CamWall AI 1.0.0

First releases of the add-ons, for CamWall 2.2 ([docs/nvr.md](docs/nvr.md), [docs/ai.md](docs/ai.md)).

- **NVR**: records in AV1 (hardware first) in 10-second segments, with a timeline, playback, clip export, notes,
  deployments with an evidence package, retention and a disk guard. Keeps camera clocks while paired. Offers
  relays of each recorded camera, and the camera's own stream, to CamWall and CamWall AI. A new viewer of a relay
  starts at the last keyframe, so the picture appears at once.
- **AI**: YOLOX-S detection on a MemryX MX3 or ONNX Runtime, tracking, and the *Event space* and *Restroom area*
  profiles with zones. Events go to CamWall's wall and the NVR's timeline, and live overlays go to CamWall. Video
  comes from the NVR's relay, else CamWall's relay, else the camera, and the AI switches over by itself.

## 2.1.0

Camera clocks and time ([docs/time.md](docs/time.md)).

- **Clock check**: every camera's clock is read every 10 minutes and after it comes back online (ONVIF; Hikvision
  and Dahua HTTP APIs for cameras without ONVIF; RTCP sender reports as a read-only fallback). Settings > Cameras
  has a **Clock** column ("45 d behind"), **Check clocks** and **Sync clocks**, and a **Sync** button per camera.
- **Automatic sync**: cameras more than 2 seconds off are set to CamWall's time (UTC, keeping their time zone).
  On by default; each camera can opt out.
- **CamWall's own time**: the operating system's sync status, or optionally internet time (off by default;
  corrects a wrong computer clock without changing it); offline, admins confirm it ("Is this time correct?") or take it from
  their phone. Cameras are only set from a trusted time.
- **Time server** (optional): SNTP on UDP 123 on Linux, macOS and Docker; on Windows the network helper turns on
  Windows Time's server. Synced ONVIF cameras are pointed at it. The network helpers open UDP 123 when it's on.
- **Offset log** `data/clock-offsets.jsonl`: every reading, sync and clock jump, for correcting recordings later.
  Settings > Time lists recent changes.
- **Hide the camera's date overlay** (ONVIF) for clocks that can't be fixed; **enter a reading by hand** for
  cameras that can't be read.
- **Fix**: cameras with clocks far off can now be added and controlled. ONVIF logins are stamped with the camera's
  own time; many cameras rejected CamWall's logins before.
- Docker images give CamWall the `cap_net_bind_service` capability for the time server.

## 2.0.0

First public release.

- Runs on **Windows, Linux (x64/ARM64) and macOS** (.NET 10), as a service, a portable copy, or in Docker.
  Installers: Windows Setup.exe, Debian/Ubuntu .deb, tarballs with install scripts.
- **Settings page**: cameras, find cameras (inspect an address, scan a network range with ONVIF discovery, add by
  snapshot or MJPEG URL), camera logins, user accounts (admin/viewer), network options.
- **Streams**: duplicate camera profiles merged, labelled Main/Sub/Third by resolution with the camera's own
  names; separate wall and full-screen streams; "Re-check streams".
- **Speed per camera**: Mesh-friendly, Fast, Live (MJPEG).
- **Video**: AV1, H.265 or H.264 per viewer, chosen from what the viewer's hardware decodes, encoded with
  NVIDIA/Intel/AMD/Apple/VA-API hardware or software; one shared encode per camera/size/codec.
- **Push feed**: one connection per browser carries all pictures and video.
- **Camera links** (`/?cam=<id>`), **Save snapshot** with name/time stamp.
- **Network access**: allowed networks, port, OS firewall rule via a least-privilege helper; secure default
  (only the CamWall computer until an admin exists; private ranges only).
- **AREDN setup assistant**, support for the newer node API (`/a/sysinfo`), `camwall.local` via mDNS.
- `--reset-admin` for computers without a screen or a forgotten password.

## 1.x

PowerShell/.NET Framework version for Windows only, used on a RACES group's AREDN camera network.
