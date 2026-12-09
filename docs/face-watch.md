# Face watch: watch for a person

With CamWall AI paired, a user with the **face search** permission can start a **live watch** from CamWall: upload a
photo of a person, or pick their face from a camera's picture, and CamWall AI raises an alert when a likely match
appears on one of the cameras it watches. The main use is a missing child or a vulnerable adult at an event.

Face watch works with or without the NVR.

> **This is not legal advice.** Live face recognition is regulated. Read [Law and policy](#law-and-policy) and confirm
> the rules with the agency you serve before you use it.

## What it can and can't do

- It reports **possible matches** only. An operator checks each alert (the enrolled photo beside the live face) and
  marks it **Confirmed** or **Not this person**. Nothing happens automatically.
- **Expect misses.** A face is checked only when it is at least 64 pixels wide in the camera's main stream, roughly
  facing the camera (turned less than about 35 degrees), and sharp. People who look down or away, wear a hat or mask,
  are far from the camera, or pass behind others are missed. Faces in door zones are skipped.
- It needs **main-stream resolution** and **entrance cameras**. An admin marks the cameras where people walk towards
  the camera at a short distance, such as entrances, gates and choke points. A wide overview camera seldom
  shows a face 64 pixels wide.
- It can also report **wrong people** who look alike. The default threshold is conservative (see below), and every
  alert shows its score.
- One enrolled face per watch, at most **10** active watches. There is no search by category (age, clothing, or
  anything else).

## Using it

### Start a watch

Open **Watch for a person** in CamWall's header. You see it only if you have the face search permission and CamWall
AI is paired. Then fill in:

1. **Photo.** Upload a photo, or choose a camera, click **Show its picture**, and drag a box around the person's face.
   Use a recent, sharp, front-facing photo with only this person in it.
2. **Label**, which operators see on alerts. For example: "Missing child, 7, blue shirt".
3. **Purpose**. For example: "Locate a missing child at the county fair".
4. **Basis**. Choose one:
   - a missing-person report
   - exigent circumstances
   - a warrant, with its reference
   - a court order, with its reference
   - the consent of the person, or of their guardian

   Consent is accepted only when the deployment is **not** run for a government agency.

The photo goes straight through CamWall to CamWall AI. CamWall does not keep it. CamWall AI checks it with the quality
gate:

- exactly one face
- at least 64 pixels wide
- roughly frontal
- sharp enough

If the photo shows several people, the page shows it with each face CamWall AI found marked and numbered. Click the
person's face, or drag a box around it, and click **Use this face**: the page crops the photo to that face and starts
the watch again. Only the cropped area is sent. You can also crop any photo yourself first with **Crop to one face**.

If the photo fails the gate for another reason, CamWall AI says why ("the face is too small", "the photo is blurred",
and so on), and you need a better photo. If it passes, CamWall AI keeps only two things, both encrypted with the add-on's secret key:

- the face's SFace embedding (128 numbers)
- a 128-pixel thumbnail of the face, used to show alerts

It deletes the photo. The photo is only ever in memory, and CamWall AI records its SHA-256 in the audit log.

**Government agency or not.** With an NVR deployment running, its **government agency** flag decides. Without one,
CamWall AI's site setting **Operating for a government agency** decides. That setting defaults to *yes*, and only an
admin can change it, in CamWall (Settings > Add-ons > Face watch) or on CamWall AI's Face watch tab. A deployment run
for a government agency refuses a watch with no recorded basis, and refuses consent as a basis.

### While a watch is active

On every **face watch camera**, CamWall AI:

1. decodes the camera's **main stream** at about 2 frames a second. It uses the NVR's relay of the main stream when
   the NVR lists one, else CamWall's relay. It never reads the stream across a routed link (an AREDN radio hop)
   unless the admin allowed camera logins for CamWall AI across routed links. Cameras that have no main stream on the
   local network are not checked.
2. maps the people the sub-stream tracker follows onto that picture. The main stream and the sub-stream must show the
   same view, which is normal.
3. looks for a face in each person's head and shoulders (YuNet), skips faces inside door zones, and applies the
   quality gate. It then aligns the face on its five landmarks to 112 x 112 pixels and computes its SFace embedding.
4. keeps the best three embeddings for each tracked person **in memory only**. It forgets them 30 seconds after the
   person leaves, and forgets all of them when no watch is active. Nothing from the live picture is stored, except
   the face crop of an alert.

The main streams run only while at least one watch is active.

### Alerts

When a face is at least as similar to an enrolled face as the threshold, CamWall shows **Possible match: \<label\>**
(severity High) to users with face search, in a banner with a sound:

- the enrolled thumbnail beside the live face
- the similarity score
- the camera and the time
- a link to the camera's live tile

Each watch alerts at most once a minute per camera.

Mark each alert **Confirmed** or **Not this person** on the Watch page.

Users without face search never see watch alerts, crops, labels or the Watch page. The alerts reach CamWall on their
own path (`/api/svc/watch-alerts`), never as tile badges. CamWall also drops any event flagged as a face match that
arrives on the badge path. They don't go to the NVR's event timeline either.

**Threshold.** The match threshold is a cosine similarity. OpenCV documents 0.363 as SFace's threshold. CamWall uses a
stricter default of **0.45**, so it raises fewer and surer alerts and misses more. An admin can change it (0.30 to
0.95) in Settings > Add-ons > Face watch.

### Ending a watch

A watch ends in these cases:

- someone clicks **End**
- someone clicks **Mark found**
- after **12 hours**. An admin can **renew** a watch once, for another 12 hours, and must record the basis again.
- when the NVR deployment it started in ends (checked every minute while the NVR answers)

A background timer enforces the 12 hours, also after a restart: a watch that ran out while CamWall AI was stopped ends
as soon as CamWall AI starts.

When a watch ends, CamWall AI deletes its embedding, its thumbnail and the face crops of its alerts. The record of the
watch stays, without any face data: label, basis, times, who did what, and the alerts with their scores and reviews.

## On the NVR's timeline

With an NVR paired, users with *face search* see each possible match as a violet diamond on the NVR's playback timeline.
It shows the watch label, the score and the review state, and clicking it plays from 5 seconds before. The NVR asks
CamWall AI for these with a token for the user, and CamWall AI checks the user's permission again against its own
account copy. Only times, labels and review states cross; crops and face data stay in CamWall AI. The markers remain
after a watch ends, because the alert records do, but the face data is gone.

## Audit

Every step goes to CamWall AI's audit log (`watch_audit` in `ai.db`): who, when, label, basis and reference, the
photo's SHA-256, and these events:

- starts, and refused starts with the reason
- alerts, with camera and score
- confirmations and dismissals
- renewals
- the end and its reason, with a note that the face data was deleted
- setting changes
- face watch cameras marked or unmarked

When an NVR is paired, the rows are copied to the NVR's audit log (signed `POST <nvr>/api/svc/audit`, actions
`facewatch.*`), where the deployment report picks them up.

## Setup for admins

1. Pair CamWall AI with CamWall. Face watch needs CamWall AI's account copy, which CamWall sends only on its own
   computer or LAN.
2. Give the **face search** permission (Settings > Users) only to the people who run watches.
3. On CamWall AI's page, open **Profiles and zones**, choose an entrance camera, and tick **Face watch camera**.
   Draw **door** zones where faces should not be checked.
4. Check the government flag: the NVR deployment's, or the site setting.
5. Make sure the face models are installed. They are in the packages; when building from source, run
   `src/CamWall.Ai/tools/get-models` (see below). CamWall AI's Face watch tab shows each camera's main-stream decoder
   while a watch is active, with these counts:
   - faces seen
   - faces that failed the quality gate
   - faces skipped in door zones
   - faces compared
   - matches

## More than one photo

A watch is a face profile: one person, one photo to start. More photos of the same person (another angle, with and
without glasses, an older photo) can be added while the watch is active: `POST /api/svc/watch/<id>/photo` with the photo
(up to 10 per watch; CamWall's watch page sends them). Each goes through the same quality gate; only its embedding and a
face thumbnail are kept, encrypted, and they are deleted when the watch ends. A face is compared with every photo and the
best score counts; the alert says which photo matched (`matchedPhoto`). The same profile idea is used by face search in
recordings ([Search](search.md#face-search-in-recordings)), whose profiles are deleted after 48 hours.

## Models

| File | What | Source | Licence |
|---|---|---|---|
| `face_detection_yunet_2023mar.onnx` | YuNet face detector, 640 x 640 input, 5 landmarks | [OpenCV Zoo](https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet) | MIT |
| `face_recognition_sface_2021dec.onnx` | SFace recogniser, 112 x 112 input, 128-number embedding | [OpenCV Zoo](https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface) | Apache-2.0 |

`tools/get-models.ps1` and `tools/get-models.sh` download them, check their SHA-256, and save their licences next to
them (`LICENSE-YuNet.txt`, `LICENSE-SFace.txt`). Model files are never committed. Both models run on ONNX Runtime's
CPU provider; they are small (a few milliseconds for each face). Running them on the MemryX MX3 is a TODO.

## Law and policy

**This section is not legal advice.** Laws differ by state and change. Confirm with the agency you serve, and its
counsel, what it may do before you start a watch.

- **Washington State, RCW 43.386** (facial recognition services used by state and local government agencies). Among
  other things, an agency may not use a facial recognition service for real-time or ongoing identification or
  surveillance unless one of these applies:
  - a warrant authorises it
  - exigent circumstances exist
  - a court order allows it, for example to locate or identify a missing person

  Agencies must also meet the chapter's accountability report, testing, training and disclosure requirements before
  they use such a service. A missing-person report alone may therefore not be enough for a government agency; record
  the warrant, court order or exigency and its reference.
- When you deploy **for** a government agency (RACES, ARES, a sheriff's or emergency management office), its rules
  apply to you. Keep the site setting at *yes*, or set the deployment's government agency flag in the NVR.
- For a private event, record the person's or guardian's consent. Ask the event organiser about signs and notices.
- Keep watches short. End each one as soon as the person is found.

## Outstanding

- **The demographic accuracy benchmark has not been run.** The false match and miss rates of SFace at this threshold,
  measured across age, sex and skin tone on a labelled benchmark set, are not yet known for this pipeline. This is a
  separate task. RCW 43.386 expects agencies to test for accuracy and unfair performance differences across subgroups
  before use.
- Running YuNet and SFace on the MemryX MX3 (they run on the CPU today).
- Cameras whose main stream and sub-stream show different views (a different crop or aspect ratio): their person
  boxes would not line up with the main stream.
