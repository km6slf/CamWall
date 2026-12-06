# Building from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download). The code is in `src/CamWall` (C#, ASP.NET Core
Kestrel web server; the web pages are plain HTML/JS in `src/CamWall/www`).

```sh
dotnet build -c Release src/CamWall
dotnet run --project src/CamWall -- --home ./devhome --open-browser
```

## Release packages

| Output | Command | Builds on |
|---|---|---|
| Windows Setup.exe + portable zip | `powershell -ExecutionPolicy Bypass -File packaging\windows\build.ps1` | Windows ([Inno Setup 6](https://jrsoftware.org/isdl.php) for Setup.exe) |
| Linux .deb + tarballs (x64, ARM64) | `sh packaging/linux/build.sh` | Linux or WSL (`dpkg-deb`) |
| macOS tarballs (+ .pkg on a Mac) | `sh packaging/macos/build.sh` | tarballs anywhere; .pkg on macOS |
| Docker image | `docker build -f packaging/docker/Dockerfile.local --build-arg ARCH=x64 -t camwall .` | after the Linux build |

Everything is written to `dist/`. Builds are self-contained single-file executables (no .NET runtime needed on
the target). Cross-building works: Windows can build the Linux and macOS executables (`dotnet publish -r
linux-x64|linux-arm64|osx-arm64|osx-x64`), but Apple silicon needs the result signed (the macOS installer applies
an ad-hoc signature).

`packaging/linux/test-deb.sh` installs the .deb in a throwaway Debian container and checks the account, service,
sudoers rule, network helper and web server:

```sh
docker run --rm -v "$PWD/dist:/dist" -v "$PWD/packaging/linux/test-deb.sh:/test.sh:ro" debian:bookworm-slim sh /test.sh
```

## Layout

```
src/CamWall/            server (C#) and www/ pages
packaging/windows/      Inno Setup script, network helper (PowerShell), build script
packaging/linux/        systemd unit, network helper (sh), sudoers rule, .deb scripts, install.sh
packaging/macos/        launchd plist, install.sh, build script
packaging/docker/       Dockerfile (from a release), Dockerfile.local (from dist/), docker-compose.yml
tools/onvif-probe.ps1   stand-alone ONVIF probe for troubleshooting cameras
docs/                   documentation
```
