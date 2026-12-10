# Changelog

## 2.2.4

CamWall 2.2.4, CamWall NVR 0.1.4 and CamWall AI 0.1.4: fixes from the B60 2.2.3 release re-test.

- **Battery cameras on a Reolink hub** (F3): inspect now asks a Reolink hub or NVR's own API which slots hold a
  camera, so a sleeping battery camera is listed every time, with the hub's name for it ("Channel 3: Side Patio") and
  the note "asleep (battery camera): video starts when it wakes". Empty slots are left out whatever ONVIF says. A camera
  ONVIF didn't report at all is added with the hub's usual stream addresses. CamWall logs in for a token and logs out
  again, so the password never appears in an address. Devices without this API are unchanged.
- **Stable channel numbers** (F3): channels are numbered by the device's video source (source 002 is always
  "Channel 3"), so names don't shift when a hub leaves a channel out of one inspect.
- **Upgrading from 2.2.1 or 2.2.2 on Linux** (F1): a service that was running but not set to start at boot is
  running again after the upgrade. Before, the older package's uninstall step didn't record it, so it was left stopped
  with a message saying it hadn't been running. The message for a service left stopped no longer makes that claim.
- **NVR recording on Intel GPUs** (F2): capped VBR (`av1_vaapi` on Intel Arc) aims 10% under the cap; it averaged
  about 7% over it.
- **Docker** (F5, F6):
  - `CAMWALL_CLOCK_SYNC=false` in the environment keeps CamWall and the NVR from setting camera clocks, without
    editing a file in a volume. It is commented in `docker-compose.hub.yml`, which also says to change `TZ` and has
    commented GPU lines for the NVR and AI.
  - The add-on images also get a minor-version tag (`km6slf/camwall-nvr:0.1`, `km6slf/camwall-ai:0.1`).
  - CamWall AI no longer says it uses a GPU for video decoding when the GPU's `/dev/dri` device isn't in the container.
- **Messages** (F7): the install message asks to create the admin account only while there is none; when the web port
  moves past more than one taken port, the note names each of them.
- README: the download names are current again (they still said 2.2.2).

## 2.2.3

CamWall 2.2.3, CamWall NVR 0.1.3 and CamWall AI 0.1.3: CamWall no longer starts with the computer unless asked to,
fixes from the B60 2.2.1 release test, and images on Docker Hub.

### Starting with the computer

- **Not at boot by default.** New installs of CamWall and the add-ons start right after installing, but not when the
  computer starts. Windows: the services are Manual; Linux: the units are started but not enabled (the `.deb` packages
  and `install.sh`). Upgrades keep the current setting. macOS: unchanged, see docs/install-macos.md.
- **Turn it on** with the new installer box **Start CamWall (CamWall NVR, CamWall AI) when Windows starts**, or in
  CamWall under **Settings > Add-ons > Start when this computer starts**, one switch each for CamWall and the add-ons
  on that computer. On Windows the change is made by a small scheduled task, **CamWall Startup Helper**, which runs as
  SYSTEM and only switches these three services between Manual and Automatic (CamWall's own service account can't
  change service settings). On Linux the CamWall package's sudoers file allows exactly `systemctl enable` and
  `disable` for the three units.
- **Add-ons on the same computer**: CamWall starts a Manual Windows service or a systemd unit that isn't enabled.
  Only a service set to **Disabled** or a **masked** unit counts as turned off on purpose.
- **Docker**: the compose files and documented `docker run` lines no longer restart the containers with the computer
  or Docker; add `--restart unless-stopped` (or `restart: unless-stopped`) for that.
- **Windows uninstallers**: a silent uninstall (`/VERYSILENT /SUPPRESSMSGBOXES`) keeps the data folder instead of
  stopping to ask whether to delete it. An interactive uninstall still asks.

### Fixes from the B60 2.2.1 release test

- **Empty hub slots** (R1): Inspect also leaves out a channel of a hub or NVR whose streams are all JPEG pictures while
  its other channels have video. The Reolink Home Hub lists an empty slot that way, with a placeholder snapshot.
  Single JPEG-only cameras are kept.
- **Main streams at once** (R2): the setting's help says that raising it can slow other programs reading the same hub
  or NVR, such as Frigate.
- **Add-on start reasons** (R3): CamWall in a container says add-ons aren't started from inside a container, and an
  add-on that already answers on its port on this computer is reported as running, not "not installed".
- **Add-on check results** (R4): turning **Start add-ons with CamWall** on and **Check now** answer with that run's
  results (waiting up to 20 s, then the page follows the rest), never the previous run's.
- **Linux, CamWall AI development builds** (R5): a computer that had a 1.0.0-dev build installs 0.1.x once with
  `apt install --allow-downgrades` (docs/install-linux.md).
- **Clock readings for hub channels** (R7): channels of one hub or NVR share its clock, so a channel the NVR doesn't
  read shows the reading taken on another channel ("the device's clock, read on garage"). ONVIF readings, which have
  whole-second resolution, say "about" (for example "on time (about +1.4 s)").
- **Release images check their downloads** (R8): the release Dockerfiles check the release tarball against the
  release's `SHA256SUMS.txt` and stop if it doesn't match.

### Docker Hub

- Each release is published to Docker Hub by GitHub Actions (`.github/workflows/docker-hub.yml`) as
  `km6slf/camwall`, `km6slf/camwall-nvr` and `km6slf/camwall-ai`, for x64 and ARM64. `docker-compose.hub.yml` runs
  all three (or the ones named) with one command. See [Docker](README.md#docker).

## 2.2.2

CamWall 2.2.2, CamWall NVR 0.1.2 and CamWall AI 0.1.2: fixes from installing 2.2.1 with the Windows installers on a
computer that had an earlier CamWall install.

- **CamWall (and the add-ons) start when their stored key can't be read.** The CamWall service didn't start after
  installing (Windows error 1053) when `C:\ProgramData\CamWall\data` held a `secret.key` from an earlier install that
  ran under another account: the key couldn't be decrypted and CamWall stopped at once. Now an unreadable or damaged
  `secret.key` is moved aside (`secret.key.unreadable-<time>`), the log says why, and a new key is made. Camera
  passwords saved under the old key have to be entered again (Settings > Camera logins, or the camera's Edit page);
  accounts and cameras are kept.
- **CamWall AI starts as a Windows service even when loading takes long.** It found its GPUs, the MemryX module and
  its models before telling Windows it had started, and Windows allows 30 s for that; a MemryX module that doesn't
  answer took 60 s on its own, so the service failed to start (error 1053). The service now starts at once and loads
  in the background; until it is ready its pages answer "CamWall AI is starting". A MemryX module that doesn't answer
  is tried once, not twice.

## 2.2.1

CamWall 2.2.1, CamWall NVR 0.1.1 and CamWall AI 0.1.1 (the add-ons' only change: their Windows installers let CamWall
start their services).

- **CamWall starts the add-ons on its computer**: when CamWall starts, it starts CamWall NVR and CamWall AI if they
  are installed on the same computer and not running yet (their service, or a copy next to CamWall's folder), from
  the first start, paired or not. Add-ons on other computers are left alone, and nothing is ever started twice.
  Turn it off in Settings > Add-ons > Start add-ons with CamWall (`"launchAddons"`). `CamWall --selftest` tests the
  rules. See [Starting the add-ons with CamWall](docs/addons.md#starting-the-add-ons-with-camwall).

## 2.2.0

Add-ons: CamWall NVR and CamWall AI ([docs/addons.md](docs/addons.md)).

### Fixes from the B60 short re-test

- **Main streams per hub**: hubs and NVRs get "Main streams CamWall may open at once" on the camera's Edit page (one
  setting for the whole device; default 1 for a multi-channel device, no limit for a single camera). A Reolink hub
  given more main streams than it can carry stalled every client, Frigate's too, instead of refusing; full screen past
  the limit now shows the sub stream and says so. A main stream on a hub that sends nothing for 15 s is treated like a
  refusal (sub stream for 10 minutes), and both fallbacks cover every channel of the device.
- **Inspect** waits up to 60 s for a slow hub to list its streams and asks once more, then says to try again; empty
  hub slots (no video size, no working snapshot) are left out.
- **NVR rate control**: capped encodes use a 1 s buffer, and NVENC aims just under the cap, so recordings and
  low-bandwidth playback stay within their caps. Low-bandwidth and transcoded playback is one timeline per recording
  run (one `EXT-X-MAP`, no discontinuities).
- **Linux packages**: the CamWall and CamWall AI install messages name the port the service really runs on.

### Fixes from the B60 re-test

- **Full-screen live video shows the main stream again** when the NVR records the sub stream: an NVR relay is used
  only for the stream it carries (or for every view with "Live video through the NVR"). CamWall's own relay works when
  CamWall runs on a fallback port.
- **Hubs that limit main streams** (Reolink "503 Exceed the number of main streams"): full screen falls back to the sub
  stream for 10 minutes and says so, and CamWall AI reads a camera's sub stream first from every source (NVR relay,
  CamWall relay, camera); at its first start it could analyse the main streams.
- **Port fallback past other copies**: a port held by another copy of the same program (e.g. a .deb install next to a
  Docker container with host networking) is skipped like any other taken port, up to 20 steps of 10, and a port taken
  between the check and the start moves on to the next (except as a Windows service). Two copies on one data folder are
  refused (`data/run.lock`).
- **Inspect**: a wrong password is no longer reported as accepted when a device answers GetCapabilities without
  checking the login; a failed or empty GetProfiles is reported ("try again") instead of offering a snapshot-only
  camera.
- **Pan/tilt controls: auto / hide** per camera, for hubs that report pan/tilt on every channel.
- **NVR**:
  - burned-in stamps no longer show missing-glyph boxes with ffmpeg 8.0;
  - low-bandwidth playback is really smaller (150 kbit/s AV1 / 300 kbit/s H.264 at 360p, at most half the recording's
    rate; `meshKbpsAv1`, `meshKbpsH264`);
  - the default total storage limit is capped at what fits above the disk guard, and the Status page explains it;
  - `config.example.json` has `"totalGb"`.
- **Clocks**: the note lists every switch that blocks setting camera clocks (CamWall's and the NVR's).
- **CamWall AI GPUs**: current Intel Arc, AMD Radeon and NVIDIA RTX 50 cards get their model name with an older
  pci.ids; virtual machine display adapters are listed as "virtual display (not usable)" and never chosen; Intel `xe`
  free memory is shown on the Hardware page; Arc Pro B50/B60 count as discrete on Windows.
- **.deb**: the install messages say "running" only when the service was started.

### Fixes from the Intel Arc B60 test (Linux, .deb and Docker)

- **NVRs and hubs with channels** (e.g. a Reolink Home Hub with five cameras) were one camera whose stream roles were
  ranked across all channels, so the NVR recorded another channel's 2880x1616 main stream as "Sub" (~28 GB a day per
  camera), and live view and CamWall AI used the wrong stream. CamWall now groups an ONVIF device's profiles by video
  source and offers each channel as its own camera, with its own Main/Sub and pan/tilt. A camera that holds several
  channels gets a warning and **Split into channels** on its Edit page; the NVR warns when "Sub" looks like a main
  stream. A device's clock is read and set once for all its channels.
- **Camera passwords are no longer on ffmpeg's command line** (visible to every local user with `ps`) in CamWall, the
  NVR or CamWall AI. ffmpeg gets a one-use loopback address; the program answers the camera's Digest or Basic login.
- **Camera clocks are only set from time known to be good right now**: an internet time check within 90 minutes, the
  Linux kernel's own sync state (max error under 1.5 s), Windows Time synced within 12 hours, the NVR's GPS, or an
  admin's or deployment's time confirmation within 4 hours. Otherwise clocks are measured and logged but not set, and
  Settings > Time and the NVR say why. Automatic setting stays on by default.
- **The NVR follows CamWall's "Keep camera clocks right"**: pairing an NVR no longer turns clock setting back on. It sets
  a clock only when CamWall, its own `clockSync` and the camera all allow it.
- **config.json clock settings**: editing `clockAutoSync`, `timeServer` or `internetTimeCheck` now takes effect at the
  next start (it was ignored after the first). After an upgrade, if config.json and the saved choice disagree, CamWall
  uses off and logs it.
- **Time inside Docker**: CamWall reads the kernel's sync state (adjtimex), so an NTP-synced host is trusted inside a
  container; a `kvm-clock` clocksource alone no longer counts as hypervisor time.
- **CamWall AI with OpenVINO or MIGraphX on Linux** loaded no detector: .NET never found the bundled
  `libonnxruntime.so`. It now finds it next to the program, and logs a clear error if ONNX Runtime can't load.
  [docs/ai.md](docs/ai.md) shows how to use the `onnxruntime-openvino` package from PyPI. Measured on the Arc Pro B60:
  8.9 ms per frame (about 45 cameras at 5 fps) against 75.9 ms on the CPU. A shutdown that could hang in OpenVINO is
  fixed.
- **Ollama context**: CamWall AI stored the model's maximum context (1,048,576) instead of what Ollama runs it with
  (`num_ctx`, e.g. 32,768); it now reads the loaded model's context (`/api/ps`).
- **Parked cars** got new tracks and pictures after every CamWall AI restart; a vehicle that looks the same at the same
  place within a day (`searchStationaryHours`) is now linked to its earlier track.
- **CamWall AI**: start-up messages say where the models really run; Intel `xe` GPUs show their memory; `GET
  /api/search?q=` works.
- **.deb upgrades** no longer enable and start a service the admin had disabled.
- **Docker**: set the time zone with `-e TZ=` (a mounted `/etc/localtime` doesn't reach .NET); CamWall AI's run line
  has the GPU device for video decoding; the NVR creates its `config.json` in the volume on first start; GPUs show
  their model names.

### Video encoding and decoding fixes (Intel Arc B60 test, Linux)

- **NVR: hardware AV1 on Intel (VA-API)**: the NVR asked every VA-API encoder for QVBR, which Intel's driver doesn't
  have for AV1, so it recorded H.265. The encoder test now tries QVBR and falls back to capped VBR per encoder (as
  CamWall's live video does), and stores ffmpeg's first telling error line, not its last.
- **NVR: burned-in stamp with VA-API** failed ("Invalid argument"), and would have dropped the stamp: the encoder's own
  `-vf` replaced the stamp's, and the VA-API device was missing. Encoder arguments no longer carry a filter; each caller
  (recorder, AV1 archive, playback transcodes, imports, exports) builds one chain ending in the encoder's upload step,
  with the encoder's device before the input. A stamped export is checked for the stamp in its first picture and made
  with `libx264` if the hardware encoder fails or loses it.
- **Hardware decoding with VA-API**: the NVR tests and uses VA-API decoding for VA-API encoders (pictures stay on the
  GPU, scaled there). CamWall's live video now tests hardware decoders too (VA-API, CUDA, Quick Sync, D3D11VA,
  VideoToolbox) and uses the first that works with each encoder, falling back to software for a stream whose hardware
  decoding gives no picture.
- **CamWall's encoder delay test** showed 0 ms for every encoder: ffmpeg 7+ read the first 0.5 s at once
  (`-readrate_initial_burst 0` means the default) and caught up slowly after a slow encoder start (Quick Sync). It now
  measures the real delay (about 40-180 ms here) and logs the raw values.
- **NVR storage**: all footage together is now limited to half of the recordings drive by default
  (`retention.totalGb`, `0` = none); the Status page shows up front what the retention settings come to at the current
  rate. The Linux install message names the port the NVR really runs on.
- **NVR playback (HLS)**: segments of one recording run now play as one timeline (one `EXT-X-MAP`, no discontinuity),
  so Safari doesn't reset its decoder every 10 s; a new run, a gap or a different encoder still starts over.

### Fixes from the first 2.2 test round

Found by testing on a second Linux host (AMD, Docker), a Windows workstation with three NVIDIA GPUs (built from
source, and with the Windows installers as services) and the development laptop.

- **AI boxes trailed moving people** (live and in playback) by 1.3-1.7 s: frames were stamped when the decoder released
  them, after its reordering wait, and the wall and the NVR guessed the video's delay. Now CamWall AI, the NVR and
  CamWall all stamp a picture by when its packets arrived (new `StreamClock`, from ffmpeg's packet times), the wall
  matches boxes to the picture it is showing, and playback interpolates boxes between analysed frames. Measured: about
  65 ms over RTSP, the same for NVR segments. The NVR's `aiBoxLagMs` default is now 0, and each camera has an overlay
  timing trim for manual correction. `CamWallAI --timing-test` measures it. Running speed uses a fit over 1.5 s of
  frame timestamps, so repeated frames don't fake a runner.
- **Windows installers and services**
  - ffmpeg installed by the installer's winget option couldn't be run by the services' accounts. All three installers
    now set up a shared copy in `C:\Program Files\CamWall ffmpeg` that the services can read, and the NVR and AI
    installers reuse it. The AI installer now writes a `config.json`, like the NVR's.
  - ffmpeg is chosen only if it can actually be opened and started (links followed); an unusable path, including a
    configured one, is logged with the reason and the next candidate is tried.
  - The NVR's encoder test now uses the same decoding as real recordings and picks a tested hardware decoder instead of
    `-hwaccel auto`, which crashed under a service account. A recorder whose hardware decoding fails moves to software
    decoding with hardware encoding before falling back to copying the camera's stream; the AV1 archive job backs off
    after repeated failures.
  - Uninstall and upgrade wait for each service to stop, so no program file is left behind.
  - CamWall's AV1 delay test ignores a slow encoder start-up, so live view isn't moved to H.265 for no reason.
  - Firewall rules: Domain and Private profiles for all three; CamWall gets an mDNS rule for `camwall.local`.
- **ffmpeg start-up**: a fresh install whose ffmpeg can't start yet (libraries still being set up) no longer leaves live
  video off for good. Nothing is cached until ffmpeg runs; CamWall, the NVR and the AI try again after 2, 5 and 15
  minutes, and Settings shows the reason. The NVR warns about ffmpeg older than 5.1.
- **GPUs (CamWall AI)**: "auto" prefers a discrete GPU with the most free memory; GPUs can be excluded
  (`"gpuExclude"` or the Hardware page); choices are saved by PCI location (`pci:04:00.0`), since the order differs
  between a service and a desktop session; video decoding uses the same GPU. On Linux, AMD APUs (such as Strix Halo)
  show as integrated with their shared memory, and an unreadable busy figure shows as unknown. New build options:
  `-p:CamWallOnnxRuntime=openvino` (Intel), and on Linux OpenVINO or MIGraphX (AMD) with your own ONNX Runtime libraries
  ([docs/ai.md](docs/ai.md)).
- **CamWall AI**: models fetched after a build are found when running from the build folder; a video source gets 25 s to
  recover before CamWall AI moves to another one, and a failed one isn't taken back for at least 3 minutes; a camera
  whose hardware decoding fails moves to software decoding.
- **Search**: near colours (teal, navy, maroon, beige...) only prefer the nearest colours instead of filtering; the best
  text matches are never filtered out; "backpack" and other bags rank by appearance; a red top no longer leaks into
  "red lower" for newly indexed people.
- **NVR**: the recording bitrate cap now holds with software AV1 (SVT-AV1's low-delay mode ignored it), and software
  recordings are limited to 15 fps (sub) and 30 fps (main); playback opened at "now" shows the newest finished segment;
  an old recorder error shows as "Last error (time)" and clears once recording is healthy; snapshot-only cameras can't
  be set to record (CamWall refuses too); RTSP-only cameras get no clock checks ("no clock interface").
- **Pairing**: `CamWallNVR --pair-code` and `CamWallAI --pair-code` print the running service's pairing code (also through
  `docker exec`). An add-on whose viewer address browsers can't reach is flagged, with an Edit link. After pairing an
  NVR, CamWall offers to record all cameras. Introductions are retried while an add-on restarts.
- **CamWall**: the mesh-node banner appears only after a mesh node has answered once; "time isn't confirmed" names the
  cause (for example the Windows Time service not running) and recognises time set by a hypervisor;
  `/api/open/<add-on id>` opens that add-on; the firewall settings are applied once, not at every start.
- **Docker**: images on Debian trixie with Intel/AMD VA-API drivers, tzdata and NVIDIA video capabilities; new
  `Dockerfile*.src` build from source with no .NET on the host; the compose files build 2.2 from source until it is
  released; the MemryX device is optional in the AI compose file.
- **Build and docs**: `get-models` checks for curl and unzip and cleans up partial downloads; Debian/Ubuntu
  prerequisites via apt (pip is blocked there); ffmpeg 5.1 or later for the NVR everywhere; executable names, firewall
  rules left by development builds, headless `--reset-admin`, time zones in containers, and the viewer address are
  documented. New `tools/sim-cameras` publishes simulated RTSP cameras for testing without hardware.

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
- **CamWall AI: event profiles** ([docs/ai.md](docs/ai.md#event-profiles)): Parade route (crowd surge onto the route,
  scatter, fallen person), Race course and finish (fallen runner, wrong-way runner, crowd crossing the course),
  Shelter entrance (aggressive pose, lingering at night, fallen person), Staging and parking (people after hours,
  vehicle in a restricted zone) and Perimeter at night (any person or moving vehicle). New zone kinds: Route,
  Restricted, Unit outline and Privacy mask. Tipping or damage (restroom area) now works, from Unit outlines or door
  zones. The Restroom area profile shows a camera placement notice.
- **CamWall AI: privacy masks**: masked areas are blacked out of every picture before detection, poses, face watch,
  snapshots and anything sent to a language model.
- **CamWall AI: rule fixes** found by the new `CamWallAI --selftest` (synthetic tracks and poses through the real
  tracker and rules): people coming out of a unit were never counted, so Medical emergency could fire for an empty
  unit; the cool-down counted from an event's start, so a long event had none; quiet scenes never learned their
  density baseline and time-based alerts waited for the 10-second heartbeat (the rules now tick once a second with
  nobody in view); Lingering counted time in view, not time near the units; a fall that made the tracker start a new
  track was never seen by the box-shape fallback; an arm move landing on the other person's body did not count as
  towards them; Group running's sensitivity leaked into Single runner.
- **CamWall AI: language model**: the model is chosen per deployment; a capability check on save and from Test
  (metadata from Ollama, LM Studio, vLLM, llama.cpp and Strata; 1, 2, 4 and 8 pictures; a 1-second video) stores
  what it accepts, with an admin override, and `GET /api/svc/health` reports it (`llm`). Event descriptions get the
  best pictures the model takes: a video clip, numbered frames from before, during and after (a 10-second buffer), a
  2 x 3 storyboard, or text, with optional numbered boxes and JSON replies. High alerts get a yes/no **double check**
  shown beside the alert (never hiding it). **Describe this scene** suggests the scene text and zones. Summaries cite
  event ids, periods without events get a one-line entry, hourly roll-ups and shift summaries read only the level
  below (`POST /api/svc/shift-summary`), a warning shows when a summary takes more than half its period, and
  **Summarize the last N minutes** and an **Ask about the events** box are on the Status and Events tabs.
- **CamWall NVR**: shows CamWall AI's double check beside the AI description.
- **Service calls**: a call's own timeout now decides how long it waits (the shared client cut every call off at
  30 s, so a shift summary could never be answered).
- **CamWall AI: GPUs** ([docs/ai.md](docs/ai.md#gpus)): the Windows build ships ONNX Runtime with DirectML, so any
  DirectX 12 GPU (NVIDIA, AMD, Intel) runs detection, pose and the face models; Linux stays on the CPU package (a
  CUDA build with `-p:CamWallOnnxRuntime=cuda`), macOS on the CPU package with CoreML. The order is MemryX MX3, then
  the discrete GPU with the most memory, then the CPU. GPUs are found without ONNX Runtime (DXGI, `/sys/bus/pci`,
  `nvidia-smi`, `system_profiler`). The Hardware page lists each GPU with its memory and driver, what CamWall AI uses
  it for or why not, its model time a second and (Windows) how busy it is. Admins choose the GPU (`"gpu"`: `auto`, a
  number, part of a name, or `off`; applies after a restart). `/api/overview` and `/api/svc/health` gain `gpus`.
  Before this, DirectML (when present) always used adapter 0, which on hybrid laptops is the integrated GPU.
- **CamWall NVR**: `POST /api/svc/audit` (CamWall AI's audit rows) and `GET /api/svc/deployment` (the running
  deployment and its government agency flag).
- **CamWall NVR** ([docs/nvr.md](docs/nvr.md)):
  - SD-card import from a folder or uploaded files. Start times come from Hikvision, Dahua/Amcrest and Reolink file
    names or the container's time. The clock-offset log corrects them (interpolated, split at clock steps). Footage
    outside every reading is marked "time unverified".
  - Full-quality clips fetched from camera SD cards for Medium and High events: ONVIF Profile G replay, then Hikvision
    ISAPI and Dahua playback, rate-capped per camera and run when the camera is quiet. The preflight's SD card check
    is automatic where the camera answers.
  - Mesh viewers get 640x360 playback (AV1 or H.264, 0.3-0.6 Mbit/s), with a Full quality button.
  - Exports can burn in the camera name and NVR time. The ICS 214 comes as PDF and editable text as well as HTML.
  - Sound per camera (`recordAudio`), recorded as Opus, played back, with a consent notice.
  - GPS time source (NMEA serial or TCP, gpsd), shown in the header and used in preflight and the deployment log.
  - Face recognition rules per deployment (Washington, California and others, other/none), with a stored
    acknowledgement before face search is turned on. Restroom-area notice. Preflight item for CamWall AI's language
    model; the model used goes into the log and report.
  - Export to USB (all deployment data, every file checked by SHA-256), then delete the deployment's data from the
    NVR, keeping its report.
  - Contracts with CamWall AI: shift summary at close-out, `GET /api/svc/deployment-policy`, deletions reported
    through `POST /api/svc/retention` (queued and retried), single-row `POST /api/svc/audit`, and a header Search link.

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
- **RTSP-only cameras** ([docs/cameras.md](docs/cameras.md)): **Add by URL** takes RTSP main and sub-stream
  addresses (with any snapshot or MJPEG address), tests them (RTSP DESCRIBE, then one frame through ffmpeg for the
  codec and size) and records them in the camera's streams. Wall pictures come from the video through ffmpeg (a
  frame every 10 s unwatched, 5-10 per second watched), live video, Save snapshot, NVR recording and CamWall AI all
  work. The camera editor's **Video streams (RTSP)** changes the addresses later, after testing them.
- **Make and model templates** (`www/camera-templates.json`): RTSP, snapshot paths and ports for Hikvision,
  Dahua/Amcrest/Lorex, Reolink, Axis, Uniview, Hanwha/Wisenet, Foscam, Tapo/VIGI, UniFi Protect, Annke, Swann,
  Wyze, Eufy, Bosch, Vivotek, Mobotix and generic cameras, with unconfirmed paths marked. **Add by URL** fills the
  addresses in from a make, model, address and channel and tests them; **Inspect** tries the templates' RTSP paths
  when a camera has no ONVIF; **Scan** shows the guessed make.
- **Record audio** per camera (CamWall NVR section of the camera editor, off by default, with a notice on consent
  laws): `recordAudio` in the camera list for add-ons and in `POST /api/svc/camera-record`.

## CamWall NVR 0.1.0 and CamWall AI 0.1.0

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
