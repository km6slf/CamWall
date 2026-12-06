# Running CamWall in Docker

Good for servers and NAS boxes that already run containers. Linux hosts only (Docker Desktop on Windows/macOS
works for testing, but host networking and GPU access are limited there).

## Build and run

The image is built from the Linux release files (`dist/linux-x64` or `dist/linux-arm64`, see
[building](building.md)):

```sh
docker build -f packaging/docker/Dockerfile --build-arg ARCH=x64 -t camwall .
docker run -d --name camwall --network host \
  -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
```

or `docker compose -f packaging/docker/docker-compose.yml up -d`.

**Host networking** (`--network host`) is recommended. CamWall discovers cameras with multicast (ONVIF), reads
the AREDN node, and announces `camwall.local`, all of which need the host's network. With port mapping instead
(`-p 8088:8088`), viewing works but scanning for cameras and `camwall.local` don't.

## First admin account

Inside a container, "this computer" is the container itself, so create the admin from the command line:

```sh
docker exec -it camwall /opt/camwall/CamWall --reset-admin admin
docker restart camwall
```

## Video encoding

The image includes Debian's ffmpeg (software encoders). For GPU encoding:

- **Intel/AMD (VA-API)**: add `--device /dev/dri:/dev/dri` (and `--group-add` the host's `render` group id).
- **NVIDIA**: install the NVIDIA Container Toolkit and add `--gpus all`; Debian's ffmpeg build includes NVENC.

## Notes

- Data (settings, cameras, accounts, logs) is in the `camwall-data` volume.
- The container makes no firewall changes: open TCP 8088 on the host if it runs a firewall.
- The image is about 860 MB, most of it ffmpeg and its libraries.
