# Running CamWall in Docker

Good for servers and NAS boxes that already run containers. Linux hosts (x64 or ARM64). Docker Desktop on
Windows/macOS works for trying it out, but host networking and GPU access are limited there.

## Build and run

The Dockerfile downloads the CamWall release for the host's architecture from GitHub, so nothing else is needed:

```sh
docker build -t camwall https://github.com/km6slf/CamWall.git#main:packaging/docker
docker run -d --name camwall --network host -e TZ=America/Los_Angeles \
  -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
```

Set `TZ` to your time zone first (see [Time zone](#time-zone)).

A specific version: add `--build-arg VERSION=2.1.0`.

### Docker Compose

Save [`packaging/docker/docker-compose.yml`](../packaging/docker/docker-compose.yml) on the host and run:

```sh
docker compose up -d
```

### From source (no .NET needed)

`Dockerfile.src`, `Dockerfile.nvr.src` and `Dockerfile.ai.src` build from source inside the .NET SDK image. The build
context is the whole repository, so this works before a release, for example for 2.2 from its development branch:

```sh
docker build -f packaging/docker/Dockerfile.src     -t camwall     https://github.com/km6slf/CamWall.git#camwall-2.2-addons
docker build -f packaging/docker/Dockerfile.nvr.src -t camwall-nvr https://github.com/km6slf/CamWall.git#camwall-2.2-addons
docker build -f packaging/docker/Dockerfile.ai.src  -t camwall-ai  https://github.com/km6slf/CamWall.git#camwall-2.2-addons
```

From a clone, use `.` (the repository root) as the context instead. The AI build also downloads its models
(about 300 MB). The add-ons' compose files (`docker-compose.nvr.yml`, `docker-compose.ai.yml`) build this way until
2.2 is released.

### From your own build

After building the Linux app (see [building](building.md)), from the repository root:

```sh
docker build -f packaging/docker/Dockerfile.local --build-arg ARCH=x64 -t camwall .
```

## First admin account

Inside a container, "this computer" is the container itself, so create the admin from the command line:

```sh
docker exec -it camwall /opt/camwall/CamWall --reset-admin admin
docker restart camwall
```

Then open `http://<host address>:8088/` and log in. Without a terminal (a script, for example), pipe the password
twice:

```sh
printf '%s\n%s\n' "$PASSWORD" "$PASSWORD" | docker exec -i camwall /opt/camwall/CamWall --reset-admin admin
docker restart camwall
```

The add-ons print their pairing code the same way: `docker exec camwall-nvr /opt/camwall-nvr/CamWallNVR --pair-code`
(see [Add-ons](addons.md#pairing)).

## Networking

**Host networking** (`--network host`) is recommended. CamWall discovers cameras with multicast (ONVIF), reads
the AREDN node, and announces `camwall.local`, all of which need the host's network. With port mapping instead
(`-p 8088:8088`), viewing works but scanning for cameras and `camwall.local` don't, and CamWall sees every viewer
as coming from Docker's bridge address (so "allowed networks" must include it). Add-ons in bridge networks need
their viewer address set: see [Add-ons](addons.md#viewer-address-docker-bridge-networks-nat-reverse-proxies).

If another program already holds port 8088 on the host, CamWall runs on the next free port 10 above it (8098, then
8108...) and its log says so (`docker logs camwall`). The add-ons do the same (8089 -> 8099, 8090 -> 8100). This
also works next to a .deb install or another container of the same program on the host network: each takes the
next port that is really free.

The container makes no firewall changes: open TCP 8088 on the host if it runs ufw/firewalld (and UDP 123 if you
turn on CamWall's time server, which works with host networking).

The time server can't use port 123 if the host already runs a time server on it (chrony with `allow`, or ntpd).
Settings > Time then says so; point cameras at the host's time server instead.

## Time zone

Containers run on UTC unless told otherwise, so snapshot stamps, logs and the add-ons' pages would show UTC. Give
every container the zone by name:

```sh
docker run ... -e TZ=America/Los_Angeles ...                # your zone (timedatectl shows the host's)
```

Mounting the host's `/etc/localtime` (`-v /etc/localtime:/etc/localtime:ro`) does **not** work for CamWall: in the
Debian trixie images `/etc/localtime` is a link to `/usr/share/zoneinfo/Etc/UTC`, so Docker mounts the host's zone
data over the file named `Etc/UTC`. `date` in the container then shows local time, but .NET takes the zone's name from
the link and stays on UTC. The compose files set `TZ` (edit the zone in them).

## Video encoding

The image (Debian trixie) includes Debian's ffmpeg 7.1 (software encoders: about one CPU core per 720p stream) and
the VA-API drivers for Intel and AMD. For GPU encoding:

- **Intel/AMD (VA-API)**: give the container the GPU and the host's `render` and `video` groups, so the
  unprivileged user in the container can open it:

  ```sh
  --device /dev/dri --group-add $(getent group render | cut -d: -f3) --group-add $(getent group video | cut -d: -f3)
  ```

  In a compose file: `devices: ["/dev/dri:/dev/dri"]` and `group_add:` with the two numbers (see the comments in
  the compose files).
- **NVIDIA**: install the NVIDIA Container Toolkit and add `--gpus all`; Debian's ffmpeg includes NVENC. The images
  set `NVIDIA_DRIVER_CAPABILITIES=video,compute,utility`, so the encoder and decoder libraries are mounted.

Settings > Network > Video encoding shows which encoders CamWall found.

CamWall AI's image runs detection with ONNX Runtime on the CPU (or a MemryX MX3). The GPU only decodes video there,
and only when the container has it: give the AI the same `--device /dev/dri --group-add ... --group-add ...` (or
`--gpus all`) as above, or it decodes in software. The CUDA build of ONNX Runtime needs the CUDA 12 and cuDNN 9
libraries, which the image doesn't include. The AI images include `pciutils` (`lspci` and its `pci.ids`), so GPUs are
listed by model name rather than as "Intel GPU (device e211)".

```sh
docker run -d --name camwall-ai --network host -e TZ=America/Los_Angeles \
  --device /dev/dri --group-add $(getent group render | cut -d: -f3) --group-add $(getent group video | cut -d: -f3) \
  -v camwall-ai-data:/var/lib/camwall-ai --restart unless-stopped camwall-ai
```

## The NVR's config.json

The NVR's images copy `config.example.json` to `config.json` in the volume on the first start (when there is none),
as the .deb does, so retention, `clockSync` and the other settings have a file to edit. The image has no editor;
copy the file out, edit it, and write it back as the container's user:

```sh
docker exec camwall-nvr cat /var/lib/camwall-nvr/config.json > config.json      # then edit config.json
docker exec -i camwall-nvr sh -c 'cat > /var/lib/camwall-nvr/config.json' < config.json && docker restart camwall-nvr
```

## Updating

```sh
docker build --no-cache -t camwall --build-arg VERSION=<new version> https://github.com/km6slf/CamWall.git#main:packaging/docker
docker rm -f camwall && docker run -d --name camwall --network host -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
```

Settings, cameras and accounts stay in the `camwall-data` volume. The image is about 1 GB, most of it ffmpeg and the GPU drivers.
