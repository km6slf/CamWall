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
`"ffmpeg"` in their config.json.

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
                          docker-compose[.nvr|.ai].yml
packaging/nvr.config.example.json   the NVR's starting config.json
tools/onvif-probe.ps1     stand-alone ONVIF probe for troubleshooting cameras
docs/                     documentation
```
