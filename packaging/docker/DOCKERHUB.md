# CamWall

A web camera wall for AREDN mesh networks and other private networks, with two optional add-ons:

| Image | What it is |
|---|---|
| `km6slf/camwall` | **CamWall**: the camera wall. Finds cameras (ONVIF, AREDN node lists, address scans), shows them live in any browser, pan/tilt, camera clocks, accounts. |
| `km6slf/camwall-nvr` | **CamWall NVR**: records the cameras (AV1, hardware encoding), playback, exports, deployments with ICS 214 close-out. |
| `km6slf/camwall-ai` | **CamWall AI**: people and vehicle detection, event alerts by profile, search, face watch, event descriptions by a local language model. |

Each image holds the programs of a [GitHub release](https://github.com/km6slf/CamWall/releases), checked against
the release's `SHA256SUMS.txt`, for x64 (`linux/amd64`) and ARM64 (`linux/arm64`, Raspberry Pi 4/5).
Tags: the version (`2.2.2`, `0.1.2`), `latest`, and for CamWall also `2.2`.

## Running

Use host networking: CamWall finds cameras by discovery and the add-ons find CamWall on the local network.

```sh
docker run -d --name camwall     --network host -v camwall-data:/var/lib/camwall         km6slf/camwall
docker run -d --name camwall-nvr --network host -v camwall-nvr-data:/var/lib/camwall-nvr km6slf/camwall-nvr
docker run -d --name camwall-ai  --network host -v camwall-ai-data:/var/lib/camwall-ai   km6slf/camwall-ai
```

These don't start again when the computer (or Docker) restarts; add `--restart unless-stopped` to have them start
with it.

All three with one command, from a compose file:

```sh
curl -fsSLO https://raw.githubusercontent.com/km6slf/CamWall/main/packaging/docker/docker-compose.hub.yml
docker compose -f docker-compose.hub.yml up -d
```

Then open `http://<host>:8088/` (CamWall), pair the add-ons under **Settings > Add-ons** (NVR on port 8089, AI on
8090), and add cameras under **Settings > Find cameras**. If a port is taken, each program moves to the next free
port 10 higher and logs which one it uses.

**GPUs.** Intel/AMD video encoding and decoding: add `--device /dev/dri --group-add <render GID> --group-add <video GID>`.
NVIDIA: `--gpus all` (with the NVIDIA container toolkit). MemryX MX3 for CamWall AI: `--device /dev/memx0` (the host
runs MemryX's driver and mxa_manager).

## More

Documentation, other installs (Windows installers, Debian packages, macOS) and the source:
https://github.com/km6slf/CamWall. Licence: GPL-3.0.
