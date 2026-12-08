# Search

CamWall AI's **Search** page finds people and vehicles in what the cameras recorded. Open it from the AI's header
(**Search**), or from the NVR, which links to `/search.html?deployment=<id>&camera=<id>` with a sign-on token.

- **Text and attribute search**: "person in a white shirt with a backpack near the stage after 2pm", or the colour,
  hat and bag chips. Results are grouped by track: the best crop, the camera, the time and a link to the clip on the
  NVR. Needs the *view recordings* permission.
- **Find this person everywhere**: from a result, a timeline of possible sightings of the same person on the
  deployment's cameras. Only within an NVR deployment that allows re-identification.
- **Face search in recordings**: by face profile (one person, one or more photos). Only for users with the *face
  search* permission (never viewers), only within an NVR deployment that has face search on, and only within the law
  (see [Face search](#face-search-in-recordings)).

Every result is a suggestion for a person to check against the recording, not an identification.

Mask and door zones: crops and faces are never saved from a box that overlaps a zone of kind `mask` or `door` (checked
by zone kind in `CropSelector.OverlapsAny` and `FaceSearchService.Process`; it can be switched to
`PrivacyMask.Covers` from the behaviour branch when the branches are merged).

## What is stored

For each tracked person, car, truck, bicycle and motorcycle, CamWall AI keeps **2 or 3 crops** (`Crops.cs`):

- the first good view as soon as the track is confirmed, then more spread over the track; a better view later
  replaces the worst one (at most one replacement every 20 s);
- at most 8 crops a frame and camera (`searchCropsPerFrame`), tracks with no crop first, then the largest;
- never from **mask** or **door** zones: a crop whose box overlaps one is not taken;
- people under 48 px tall and vehicles under 24 px in the analysed picture are skipped;
- **budgeted by the scheduler**: when the detector is overloaded (level 2) only a first crop per track is taken, at
  most 2 a frame, and nothing while 8 crops wait; normally up to 48 may wait.

Each crop is analysed on one worker thread, in batches of up to 8:

- a **SigLIP** image embedding (768 numbers, stored as float16);
- a **re-identification** embedding for people (256 numbers, float16), if the model is installed;
- **clothing attributes**: upper and lower colour (black, white, grey, red, orange, yellow, green, blue, purple, pink,
  brown), hat, bag. Colours combine a colour histogram of the torso or legs (60 %) with SigLIP zero-shot prompts
  ("a photo of a person wearing a red shirt", 40 %). SigLIP sees the whole crop, so "red pants" fits a person in a red
  top and blue jeans too; its vote therefore only counts for colours the region's own pixels show (in full from a 10 %
  share), so a top's colour doesn't leak to the legs. The regions come from the body pose when the track has a fresh one
  (shoulders, hips, ankles), else from fixed parts of the box. Hat and bag: how much better "a person wearing a hat /
  cap" ("carrying a bag", "with a handbag", "wearing a backpack") fits the crop than "a photo of a person"; a bag the
  detector sees on the person counts too. Vehicles get one colour;
- a **JPEG thumbnail** (no taller than 256 px) in `data/search/crops/<camera>/<yyyyMMddHH>/<id>.jpg`.

Rows go to the `crops` table in `ai.db` (created by the search code itself), and the track row gets its deployment
and majority attributes.

**Parked vehicles** aren't stored again and again: after a restart of CamWall AI (or when the tracker loses a car
behind a passer-by) a parked car gets a new track. A new vehicle track whose first crop shows the same thing (SigLIP
cosine 0.9 or more) in the same place (box overlap, IoU, 0.7 or more) on the same camera as a track seen within the
last 24 hours is linked to that track instead: it stores no crops, and the earlier track's end time moves on to when
the car was last seen. `searchStationaryHours` in `config.json` sets the window (0 turns this off). People are never
linked this way. The search status counts the links (`stationaryLinked`).

### Vector search: brute force, not sqlite-vec

The embeddings are also held in memory (float16) and a query is a brute-force cosine scan after the filters (time,
camera, deployment, label, zone, attributes), in parallel above 2,000 candidates. We chose this over sqlite-vec
because:

- it needs no native SQLite extension, which would have to be built and shipped for every platform (Windows x64,
  Linux x64 and arm64, macOS) and loaded into Microsoft.Data.Sqlite;
- the filters cut the candidates first, and a deployment holds at most a few hundred thousand crops: 768 float16
  numbers are 1.5 KB, so 100,000 crops are 150 MB of memory and a full scan takes tens of milliseconds;
- results are exact.

If deployments grow past a few hundred thousand crops, an approximate index (sqlite-vec, or HNSW) is the next step.

## Text and attribute search

The query (`Search.cs`, `QueryParser`) is read for:

- **time**: "today", "yesterday", "last night", "this morning / afternoon / evening / night", "last 30 minutes",
  "past 2 hours", "after 2pm", "before 14:30", "between 1 and 3pm" (local time of the AI computer);
- **cameras and zones** by name ("on the gate camera", "near the stage");
- **colours** and the **garment** they go with: "red top", "blue jeans" (lower), a colour alone counts as the upper
  body. The eleven attribute colours filter; colours between them (teal, turquoise, navy, maroon, burgundy, beige,
  khaki, olive, tan, gold, silver, lavender, coral...) only prefer the nearest ones (teal: green or blue; navy: blue
  or black) and filter nothing;
- **hat / cap / beanie**, **bag / backpack / handbag**, with "no" and "without";
- **what**: person (man, woman, child...), car, truck, van, bicycle, motorcycle.

The page's chips, camera, deployment and time pickers override what the text says. Candidates are filtered by time,
camera, deployment, label and zone; crops that clearly lack an asked-for colour (none of it in the region's
histogram, and not its named colour) or clearly have no hat when one is asked for are dropped, except the tracks
SigLIP ranks highest for the text (the best quarter of the result limit, at least 5): the attributes are guesses,
and a teal top whose pixels counted as blue still fits "teal top" best. The rest are ranked by the cosine between the
crop and the text ("a photo of a person wearing a red top"; carried things read "a person carrying a backpack"),
plus a small bonus for agreeing attributes. Bags filter nothing and add only a little (the bag score also fires on
jackets and shoulders): the text similarity ranks them. Results are grouped by track (its best crop) with a clip link to the NVR's player 3 seconds
before the crop (`<NVR viewer URL>/?cam=<id>&utc=<ms on the NVR's clock>`). Every search is audited
(`search.text`).

## Find this person everywhere

Shown on a person result when its deployment allows re-identification (`reidAllowed` in the deployment policy: on by
default, off for government-agency deployments). It compares the track's crops with every person crop of the same
deployment, keeps the best match per track above a threshold (0.60 with the re-identification model), and shows them
on a timeline, one lane per camera, plus a grid. Without the re-identification model it falls back to appearance
(SigLIP similarity 70 % and colour histograms 30 %, threshold 0.80). Refusals and searches are audited
(`search.reid`, `search.reid.refused`).

## Face search in recordings

**Storing faces.** Only while the camera's deployment allows face search (face mode not *off*, and for a
jurisdiction other than Washington only once an admin has acknowledged that local law may prohibit face
recognition): faces are looked for inside tracked people only, in the main stream when a LAN source has it (decoded
at 2 fps, at most one frame every 2 s per camera when the detector is overloaded), else in the analysed picture. Faces
in door or mask zones are skipped. The quality gate (`FaceModels.Check`: at least 64 px wide, sharp enough, yaw under
about 35 degrees) applies, then SFace. Each track keeps its **best 3 faces**: the embedding and a 112 px face
thumbnail, both encrypted with the add-on's secret key, in the `faces` table.

**Face profiles.** A face profile is one person: a label, a purpose, and one or more photos (up to 10); more photos
can be added later. Each photo passes the same gate (with several faces, the page asks which one). Only the photo's
SHA-256 (in the audit log), its embedding and a 112 px face thumbnail (encrypted) are kept; **the photo itself is
never stored**. Profiles and their embeddings are **deleted 48 hours after they were made**, or at once with Delete
(the housekeeping checks every 15 s). A search compares each stored face with every photo of the profile; the best
score counts and the result says which photo matched. The live [face watch](face-watch.md) uses the same idea: more
photos can be added to a watch.

**Modes.**

- **Single lookup**: separate possible sightings, best first (at most 20). No timeline.
- **Tracking search**: every possible sighting across cameras, in time order, on a timeline.

**Rules** (`FaceSearch.cs`; design guidance, not legal advice). The NVR's deployment policy carries
`jurisdiction`: `washington`, `california-other` or `none` (missing counts as `washington`).

| | Washington (RCW 43.386) | California and other (`california-other`, `none`) |
|---|---|---|
| Face storage and search | face mode *single*, *tracking* or *live* | face mode not *off* **and** `faceAck` (the admin's acknowledgement); without it nothing is stored and every search is refused |
| Single lookup | allowed | allowed, always with the warning that some states, counties and cities prohibit or restrict face recognition |
| Tracking search | only when the deployment's face mode is *tracking* or *live*, with a basis (warrant, exigent circumstances, or a court order to locate a missing person or identify a deceased one) and its reference; refused for a government-agency deployment with no recorded basis | allowed, with the same warning |

TCR serves South Orange County, California: its deployments use `california-other`.

Results are labelled **possible match**, with the score (SFace cosine; the threshold is the face watch threshold,
default 0.45), the matched photo, the camera, the time and a link to the clip. There are no fields for age, sex, race
or any other protected characteristic. Opening a result's clip goes through `/api/search/face/open` and is audited.

**Audit.** Every profile made, photo added or refused, profile deleted or expired, search (mode, basis, reference,
deployment, jurisdiction, photo SHA-256s, number of results), refusal, opened result, and every change of a
deployment's face mode, basis, jurisdiction, acknowledgement or re-identification setting goes to `search_audit` and
is copied to the NVR (`search.face.single`, `search.face.tracking`, `search.face.refused`, `search.face.result_opened`,
`search.face.mode`, `search.face.profile...`, `search.face.photo...`).

## Retention

- **Without an NVR**: crops (with their files), tracks and faces are deleted after **24 hours**.
- **With an NVR**: they stay until the NVR deletes the recordings and calls `POST /api/svc/retention`, with a backstop
  of `searchKeepDays` (31) days. Tracks that have crops are no longer deleted after 24 hours.
- Face profiles: 48 hours (above). Face search records (who searched, the results' track ids, no faces): 48 hours.

## Contracts with the NVR

All three are signed service calls (`CamWall.Core` `Svc`), times in UTC milliseconds on the sender's clock (the AI
converts with the measured clock offset).

**`GET /api/svc/deployment-policy?camera=<id>&utc=<ms>`** (the AI calls the NVR) ->

```json
{ "ok": true, "deployment": { "id": 7, "name": "County fair", "state": "running", "isGovernment": false,
  "faceMode": "off|single|tracking|live", "faceBasis": "warrant|exigent|court_order|null", "faceRef": "...",
  "reidAllowed": true, "startUtc": 0, "endUtc": 0, "jurisdiction": "washington|california-other|none",
  "faceAck": false } }
```

or `"deployment": null`. Cached a minute per camera, asked in the background (never on the detector thread), and
asked again before a face search or find-everywhere. With no NVR, or no answer for 5 minutes, there is no deployment:
no faces, no re-identification, 24-hour retention. Each deployment seen is stored (`search_deployments`).

**`POST /api/svc/retention`** (the NVR calls the AI), one of:

```json
{ "camera": "gate", "beforeUtc": 1765000000000 }
{ "camera": "gate", "fromUtc": 1765000000000, "toUtc": 1765003600000 }
{ "deployment": "7" }
```

`camera` may be left out (all cameras). Deletes the crops (and their files), faces and tracks in the span; answers
`{"ok": true, "deleted": {"crops": n, "faces": n, "tracks": n}}`, and is audited (`search.retention`). Only the
paired NVR may call it.

**`POST /api/svc/audit`** (the AI calls the NVR) `{utc, user, action, detail}`, one call per audit row, sent within
about 5 seconds and retried (at least once: after a timeout a row may arrive twice; `detail.aiAuditId` identifies it); `detail.deployment` is a number when the deployment id is one. An NVR that answers
`{"stored": 0}` gets the row again in the older form `{"entries": [{utc, user, action, detail}]}`.

## Models

| File | What | Licence and data |
|---|---|---|
| `siglip_vision.onnx`, `siglip_text.onnx`, `siglip_tokenizer.json` | SigLIP base/16 224 px, int8 (Xenova's ONNX export of google/siglip-base-patch16-224) | Apache-2.0. Trained on WebLI (Google, not released). |
| `person-reidentification-retail-0277.onnx` | Intel Open Model Zoo re-identification, 256 x 128, 256 numbers, converted from Intel's OpenVINO IR | Apache-2.0 by Intel's designation. Intel does not disclose the training data; we rely on the designation. |
| `face_detection_yunet_2023mar.onnx`, `face_recognition_sface_2021dec.onnx` | as for [face watch](face-watch.md#models) | MIT, Apache-2.0 |

`tools/get-models` downloads them with SHA-256 checks; the re-identification model is converted by
`tools/omz-reid-to-onnx.py` (Python 3 with numpy and onnx). Details and hashes: `src/CamWall.Ai/models/README.md`.

**Where they run**: the SigLIP image and text encoders run on the CPU. The shipped SigLIP file is quantized to 8-bit
integers, and DirectML (ONNX Runtime 1.24) crashes the whole program loading it, so `config.json` `"search": "gpu"`
is opt-in, for a float SigLIP export or a CUDA build. `"search": "off"` turns search off. The re-identification
model runs on the GPU CamWall AI chose (see the Hardware page), or on the CPU with `"reid": "onnx-cpu"`.

**Re-identification is pluggable**: `config.json` `"reidModel"` names another ONNX file in `models/` (see `ReId.cs`
for the input conventions and the optional `<model>.json` sidecar), `"reid": "off"` turns it off. Do not use weights
trained on research-only or withdrawn datasets (Market-1501, DukeMTMC-reID, MSMT17, CUHK03), which rules out the
Torchreid/OSNet model-zoo checkpoints. An OSNet trained on the synthetic RandPerson or PersonX data, or DINOv2, are
alternatives an admin can plug in under their own terms.

## Measured

Test setup (2026-12-07): Windows 11, Intel Core Ultra 9 275HX (24 cores), everything on the CPU (ONNX Runtime 1.32
CPU provider; the MemryX module and the GPU were busy with other work, and the CPU was shared with three other CamWall
AI instances). Two looping test cameras: a city crossing crowd (640 x 360 analysed, 1920 x 1080 main) and a talking-head
clip (640 x 360, 1280 x 720 main), Event space profile, 5 fps asked; the CPU detector ran at about 2 fps per camera
(YOLOX-S 300-500 ms a frame), so the scheduler stayed at level 2 and the crop budget was the degraded one (a first
crop per track, at most 2 a frame).

| What | Measured |
|---|---|
| Crops stored | 666 in the first 10.4 minutes (64 a minute, 2 cameras); 583 tracks; 1,400 people skipped as too small, 5,397 offers held back by the overload budget; 0 errors |
| SigLIP image embedding (int8, CPU, 4 threads) | 450-720 ms a crop under that load (50-200 ms on an idle CPU) |
| Re-identification embedding | 0287: 27 ms (offline) / 50-55 ms in the service; 0277: 78 ms offline / about 140 ms in the service |
| Worker load | 28-98 % of one worker thread (the embedding is the cost) |
| Storage | JPEG 3.3 KB a crop on average; database 2.5 KB a crop (1,536 B SigLIP + 512 B re-id + 132 B histograms + row); about 5.8 KB a crop, so about 22 MB an hour for these two cameras at this crop rate (more on a GPU, where 2-3 crops a track are kept). Faces: 9.1 KB each (encrypted embedding and thumbnail) |
| Text query | 176-490 ms end to end, of which the text embedding is 170-320 ms and the filtered cosine scan of about 500 crops 0-23 ms |
| Find everywhere | 9-68 ms over about 510 crops |
| Face search | 8-11 ms over 33 stored faces after the first call (6 s on the first call while the CPU was saturated) |
| Faces stored | 34 in 10 minutes: 1,216 faces found, 873 failed the quality gate (crowd faces are small), 25 skipped in a door zone during the zone test |

Checked by eye (contact sheets of the top 20 results, 10 minutes of the crossing clip):

- "person in a white shirt": about 18 of 20 wear a white or light shirt (one striped).
- "person with a backpack": 20 of 20 carry a bag; 6 of them a backpack, the rest handbags and shoulder bags (the bag
  attribute does not tell a backpack from a handbag; the text ranking prefers backpacks only slightly).
- "red top": 20 of 20 red or magenta tops.
- A door zone over the left half of the crossing camera: 258 crops refused in a minute, none of the 40 crops taken
  after it overlapped the zone.

Re-identification candidates on hand-labelled sets from the crossing clip (the query person's other tracks against
everyone else the search returned; cosine; AUC 1.0 = perfect separation):

| Model | Set A (10 crops of the person, 20 others) | Set B (a half-visible person, 2 of 22) | ms a crop (offline, CPU) |
|---|---|---|---|
| OMZ person-reidentification-retail-0277 | same 0.79 (min 0.63), others max 0.27, AUC 1.00 | same 0.52, others max 0.57, AUC 0.98 | 78 |
| OMZ person-reidentification-retail-0287 | same 0.81 (min 0.67), others max 0.34, AUC 1.00 | same 0.40, others max 0.57, AUC 0.85 | 27 |
| SigLIP image embedding (already computed) | same 0.93, others max 0.91, AUC 0.99 | same 0.88, others max 0.90, AUC 0.95 | (shared) |
| DINOv2 ViT-S/14 | same 0.69, others max 0.85, AUC 0.39 | AUC 0.00 | 478 |

On all 714 person crops, with "same track" as the label (noisy: tracker switches and the looping clip put the same
person in many tracks), the AUCs were 0.72 (0277), 0.68 (0287), 0.72 (DINOv2) and 0.69 (SigLIP). DINOv2's
self-supervised features follow pose and background more than the person, so it is not used. The OMZ models leave the
widest gap between the same person and others, so the threshold can sit in the gap (0.60); SigLIP's scores are bunched
(0.82-0.93), which is why it is only the fallback. 0277 is the default.

## Limits

- Colours shift under night lighting, infrared (no colour at all) and strong colour casts. Small or distant people
  (under 48 px in the analysed picture) get no crop; crops come from the analysed sub-stream, so a 640 x 360 stream
  gives small, soft crops.
- SigLIP ranks by overall similarity: a query matches crops that look like the description, not necessarily the
  exact garment. Rare items (a lanyard, a logo) are unreliable.
- Re-identification across cameras depends on similar clothing and views; the same person in another jacket is a
  different person to it, and people in similar clothes are confused.
- Face search needs faces at least 64 px wide and roughly frontal; most crowd footage gives few. The SFace threshold
  has not been benchmarked across demographic groups (see [Face watch](face-watch.md#outstanding)).
