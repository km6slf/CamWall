# Building from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download). The code is C# with an ASP.NET Core Kestrel web
server in each program; the web pages are plain HTML/JS in each program's `www` folder.

```sh
dotnet build -c Release src/CamWall
dotnet run --project src/CamWall -- --home ./devhome --open-browser
```

The add-ons build and run the same way, each with its own home folder:

```sh
dotnet run --project src/CamWall.Nvr -- --home ./devhome-nvr      # CamWall NVR on http://localhost:8089/
dotnet run --project src/CamWall.Ai -- --home ./devhome-ai        # CamWall AI on http://localhost:8090/
```

CamWall AI needs its model files first: `src/CamWall.Ai/tools/get-models.ps1` (Windows) or
`src/CamWall.Ai/tools/get-models.sh` (Linux, macOS) downloads them into `src/CamWall.Ai/models` (see its
[README](../src/CamWall.Ai/models/README.md)). Both add-ons need ffmpeg on the PATH, next to the program, or set as
`"ffmpeg"` in their config.json (the NVR needs ffmpeg 5.1 or later).

`get-models.sh` needs `curl` and `unzip`. The re-identification model is converted from Intel's OpenVINO files by
Python 3 with numpy and onnx; without them that one model is left out, with a warning. On Debian and Ubuntu, pip
refuses to install into the system Python (PEP 668), so use the distribution's packages:

```sh
sudo apt install curl unzip python3-numpy python3-onnx
```

On other systems, use a virtual environment and run `get-models.sh` with it active:

```sh
python3 -m venv ~/cw-venv && ~/cw-venv/bin/pip install numpy onnx
. ~/cw-venv/bin/activate && sh src/CamWall.Ai/tools/get-models.sh
```

On Windows, `pip install numpy onnx` works. If a download fails, the scripts remove the half-downloaded `*.part`
files, so running them again starts clean.

The built programs are `CamWall`, `CamWallNVR` and `CamWallAI` (`.exe` on Windows) in each project's
`bin/Release/net10.0/` folder. The models are copied there at build time: after fetching them, build CamWall AI
again before starting `CamWallAI` directly.

**Windows firewall and test builds.** The first time a program listens on the network, Windows asks whether to allow
it. Accepting adds inbound **Allow** rules for that program, often for both Private and Public networks. The rules
stay after the build is deleted. For test runs, choose **Cancel** (or allow Private networks only). To remove the
rules, in an administrator PowerShell:

```powershell
Get-NetFirewallRule -DisplayName camwall*.exe | Remove-NetFirewallRule
```

## Release packages

Each build script takes the product to build: CamWall (the default), the NVR, the AI, or all three.

| Product | Output (in `dist/`) | Command | Builds on |
|---|---|---|---|
| CamWall | `CamWall-<v>-windows-x64-setup.exe`, `CamWall-<v>-windows-x64-portable.zip` | `powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1` | Windows ([Inno Setup 6](https://jrsoftware.org/isdl.php) for Setup.exe) |
| | `camwall_<v>_amd64.deb`, `_arm64.deb`, `camwall-<v>-linux-<x64\|arm64>.tar.gz` | `sh packaging/linux/build.sh` | Linux or WSL (`dpkg-deb`) |
| | `camwall-<v>-macos-<arm64\|x64>.tar.gz` (+ `CamWall-<v>-macos-<arch>.pkg` on a Mac) | `sh packaging/macos/build.sh` | tarballs anywhere; .pkg on macOS |
| | Docker image `camwall` | `docker build -f packaging/docker/Dockerfile.local --build-arg ARCH=x64 -t camwall .` | after the Linux build |
| CamWall NVR | `CamWallNVR-<v>-windows-x64-setup.exe` | `powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1 -Product NVR` | Windows (Inno Setup 6) |
| | `camwall-nvr_<v>_amd64.deb`, `_arm64.deb`, `camwall-nvr-<v>-linux-<arch>.tar.gz` | `sh packaging/linux/build.sh nvr` | Linux or WSL (`dpkg-deb`) |
| | `camwall-nvr-<v>-macos-<arch>.tar.gz` | `sh packaging/macos/build.sh nvr` | anywhere |
| | Docker image `camwall-nvr` | `docker build -f packaging/docker/Dockerfile.nvr.local --build-arg ARCH=x64 -t camwall-nvr .` | after the Linux build |
| CamWall AI | `CamWallAI-<v>-windows-x64-setup.exe` | `powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1 -Product AI` | Windows (Inno Setup 6) |
| | `camwall-ai_<v>_amd64.deb`, `_arm64.deb`, `camwall-ai-<v>-linux-<arch>.tar.gz` | `sh packaging/linux/build.sh ai` | Linux or WSL (`dpkg-deb`) |
| | `camwall-ai-<v>-macos-<arch>.tar.gz` | `sh packaging/macos/build.sh ai` | anywhere |
| | Docker image `camwall-ai` | `docker build -f packaging/docker/Dockerfile.ai.local --build-arg ARCH=x64 -t camwall-ai .` | after the Linux build |

Docker images can also be built from source with no .NET on the host: `packaging/docker/Dockerfile.src`,
`Dockerfile.nvr.src` and `Dockerfile.ai.src` build in the .NET SDK image (the AI one installs curl, unzip,
python3-numpy and python3-onnx there and fetches the models). The context is the repository root or a git URL:

```sh
docker build -f packaging/docker/Dockerfile.nvr.src -t camwall-nvr .
docker build -f packaging/docker/Dockerfile.nvr.src -t camwall-nvr https://github.com/km6slf/CamWall.git#camwall-2.2-addons
```

The release Dockerfiles (`Dockerfile`, `Dockerfile.nvr`, `Dockerfile.ai`) download a release tarball; their
`VERSION` default must match the project version below.

`-Product All` (Windows) or `all` (Linux, macOS) builds all three. Versions come from each project file:
`<Version>` for CamWall and the NVR, `<InformationalVersion>` (else `<Version>`) for CamWall AI.

Everything is written to `dist/`. Builds are self-contained single-file executables (no .NET runtime needed on
the target). Cross-building works: Windows can build the Linux and macOS executables (`dotnet publish -r
linux-x64|linux-arm64|osx-arm64|osx-x64`), but Apple silicon needs the result signed (the macOS installers apply
an ad-hoc signature).

The CamWall AI builds run `src/CamWall.Ai/tools/get-models` first, so the packages include the models. The MemryX
MX3 backend needs `native/memx-shim`, a small C wrapper over MemryX's runtime: the Windows build compiles it with
`native/memx-shim/build.cmd` when the MemryX SDK is installed (`C:\Program Files\MemryX`) and the Visual Studio C++
tools are present; the Linux build compiles it with CMake when the `memx-accl` headers are installed, and only puts
it in the package for the build machine's own architecture. Without the shim, CamWall AI uses ONNX Runtime. A
compiled `models/memryx/yolox_s.dfp` is included when it exists (see the models README for compiling it).

The add-ons install the same way CamWall does: a Windows service under its own virtual account (`CamWallNVR`,
`CamWallAi`) with a firewall rule for its port on private networks, a systemd unit with its own system account
(`camwall-nvr`, `camwall-ai`, added to the `video` and `render` groups, and for the AI the group of `/dev/memx*`),
or a launchd daemon with a hidden account (`_camwallnvr`, `_camwallai`).

`packaging/linux/test-deb.sh` installs the CamWall .deb in a throwaway Debian container and checks the account,
service, sudoers rule, network helper and web server:

```sh
docker run --rm -v "$PWD/dist:/dist" -v "$PWD/packaging/linux/test-deb.sh:/test.sh:ro" debian:bookworm-slim sh /test.sh
```

## Layout

```
src/CamWall/              CamWall server (C#) and www/ pages
src/CamWall.Core/         code shared by CamWall and the add-ons
src/CamWall.Nvr/          CamWall NVR (recording, playback, deployments) and its www/ pages
src/CamWall.Ai/           CamWall AI (detection, tracking, event profiles), www/ pages, models/, tools/get-models
native/memx-shim/         C wrapper over the MemryX runtime for CamWall AI (build.cmd, CMakeLists.txt)
packaging/windows/        Inno Setup scripts (CamWall.iss, CamWallNVR.iss, CamWallAI.iss), network helper
                          (PowerShell), build.ps1 [-Product CamWall|NVR|AI|All]
packaging/linux/          CamWall's systemd unit, network helper (sh), sudoers rule, .deb scripts, install.sh;
                          nvr/ and ai/ hold each add-on's unit, .deb scripts and install.sh; build.sh [camwall|nvr|ai|all]
packaging/macos/          CamWall's launchd plist and install.sh; nvr/ and ai/ the add-ons';
                          build.sh [camwall|nvr|ai|all]
packaging/docker/         Dockerfile[.nvr|.ai] (from a release), Dockerfile[.nvr|.ai].local (from dist/),
                          Dockerfile[.nvr|.ai].src (from source, in the .NET SDK image), docker-compose[.nvr|.ai].yml
packaging/nvr.config.example.json   the NVR's starting config.json
tools/onvif-probe.ps1     stand-alone ONVIF probe for troubleshooting cameras
tools/sim-cameras/        simulated RTSP cameras for testing (mediamtx + ffmpeg)
docs/                     documentation
```
