# Running CamWall in Docker

Good for servers and NAS boxes that already run containers. Linux hosts (x64 or ARM64). Docker Desktop on
Windows/macOS works for trying it out, but host networking and GPU access are limited there.

## Build and run

The Dockerfile downloads the CamWall release for the host's architecture from GitHub, so nothing else is needed:

```sh
docker build -t camwall https://github.com/km6slf/CamWall.git#main:packaging/docker
docker run -d --name camwall --network host \
  -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
```

A specific version: add `--build-arg VERSION=2.1.0`.

### Docker Compose

Save [`packaging/docker/docker-compose.yml`](../packaging/docker/docker-compose.yml) on the host and run:

```sh
docker compose up -d
```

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

Then open `http://<host address>:8088/` and log in.

## Networking

**Host networking** (`--network host`) is recommended. CamWall discovers cameras with multicast (ONVIF), reads
the AREDN node, and announces `camwall.local`, all of which need the host's network. With port mapping instead
(`-p 8088:8088`), viewing works but scanning for cameras and `camwall.local` don't, and CamWall sees every viewer
as coming from Docker's bridge address (so "allowed networks" must include it).

The container makes no firewall changes: open TCP 8088 on the host if it runs ufw/firewalld (and UDP 123 if you
turn on CamWall's time server, which works with host networking).

The time server can't use port 123 if the host already runs a time server on it (chrony with `allow`, or ntpd).
Settings > Time then says so; point cameras at the host's time server instead.

## Video encoding

The image includes Debian's ffmpeg (software encoders: about one CPU core per 720p stream). For GPU encoding:

- **Intel/AMD (VA-API)**: add `--device /dev/dri:/dev/dri` and `--group-add $(getent group render | cut -d: -f3)`.
- **NVIDIA**: install the NVIDIA Container Toolkit and add `--gpus all`; Debian's ffmpeg includes NVENC.

Settings > Network > Video encoding shows which encoders CamWall found.

## Updating

```sh
docker build --no-cache -t camwall --build-arg VERSION=<new version> https://github.com/km6slf/CamWall.git#main:packaging/docker
docker rm -f camwall && docker run -d --name camwall --network host -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
```

Settings, cameras and accounts stay in the `camwall-data` volume. The image is about 860 MB, most of it ffmpeg.
