#!/bin/sh
# Builds CamWall and its add-ons for Linux: .deb packages and tarballs for x64 and ARM64 (Raspberry Pi 4/5 with
# 64-bit OS, etc.). Needs: .NET 10 SDK, dpkg-deb (Debian/Ubuntu, or WSL). Run from the repo root:
#   sh packaging/linux/build.sh [camwall|nvr|ai|all]        (default: camwall)
#   camwall: dist/camwall_<v>_<deb-arch>.deb         dist/camwall-<v>-linux-<arch>.tar.gz
#   nvr:     dist/camwall-nvr_<v>_<deb-arch>.deb     dist/camwall-nvr-<v>-linux-<arch>.tar.gz
#   ai:      dist/camwall-ai_<v>_<deb-arch>.deb      dist/camwall-ai-<v>-linux-<arch>.tar.gz
#            (runs src/CamWall.Ai/tools/get-models.sh first, and builds native/memx-shim when the MemryX SDK
#            (memx-accl headers) and CMake are installed: the shim goes only into the package for this machine's
#            architecture)
set -eu
repo=$(cd "$(dirname "$0")/../.." && pwd)
pkg="$repo/packaging/linux"
product=${1:-camwall}
mkdir -p "$repo/dist"
case "$(uname -m)" in x86_64|amd64) host_arch=x64 ;; aarch64|arm64) host_arch=arm64 ;; *) host_arch=none ;; esac

version_of() { # csproj [property...]: first property found
  f=$1; shift
  for p in "$@"; do
    v=$(sed -n "s:.*<$p>\(.*\)</$p>.*:\1:p" "$f" | head -1)
    [ -n "$v" ] && { echo "$v"; return; }
  done
  echo "no version in $f" >&2; exit 1
}

publish() { # csproj out arch prebuilt-name
  rm -rf "$2"
  if [ -n "${PREBUILT:-}" ] && [ -d "$repo/dist/$4" ]; then cp -r "$repo/dist/$4" "$2"
  else dotnet publish "$1" -c Release -r "linux-$3" -o "$2" -nologo -v q; fi
}

deb_size_control() { # root control-template version deb-arch
  size=$(du -sk "$1" | cut -f1)
  sed -e "s/@VERSION@/$3/" -e "s/@ARCH@/$4/" -e "s/@SIZE@/$size/" "$2" > "$1/DEBIAN/control"
}

build_camwall() {
  version=$(version_of "$repo/src/CamWall/CamWall.csproj" Version)
  for arch in x64 arm64; do
    deb_arch=$([ "$arch" = x64 ] && echo amd64 || echo arm64)
    out="$repo/dist/linux-$arch"
    publish "$repo/src/CamWall/CamWall.csproj" "$out" "$arch" "publish-linux-$arch"
    rm -rf "$out/tools/windows"

    # ---- .deb
    root=$(mktemp -d)
    mkdir -p "$root/DEBIAN" "$root/opt/camwall" "$root/usr/lib/camwall" "$root/lib/systemd/system" \
             "$root/etc/sudoers.d" "$root/usr/share/applications" "$root/usr/bin" "$root/usr/share/doc/camwall"
    cp -r "$out/." "$root/opt/camwall/"
    chmod 755 "$root/opt/camwall/CamWall"
    install -m 0755 "$pkg/network-helper" "$root/usr/lib/camwall/network-helper"
    install -m 0644 "$pkg/camwall.service" "$root/lib/systemd/system/camwall.service"
    install -m 0440 "$pkg/sudoers" "$root/etc/sudoers.d/camwall"
    install -m 0644 "$pkg/camwall.desktop" "$root/usr/share/applications/camwall.desktop"
    ln -s /opt/camwall/CamWall "$root/usr/bin/camwall"
    cp "$repo/LICENSE" "$root/usr/share/doc/camwall/copyright"
    deb_size_control "$root" "$pkg/debian/control" "$version" "$deb_arch"
    for s in postinst prerm postrm; do install -m 0755 "$pkg/debian/$s" "$root/DEBIAN/$s"; done
    dpkg-deb --root-owner-group --build "$root" "$repo/dist/camwall_${version}_${deb_arch}.deb" >/dev/null
    rm -rf "$root"

    # ---- tarball (other systemd distributions)
    tdir=$(mktemp -d); t="$tdir/camwall-$version-linux-$arch"
    mkdir -p "$t/app"
    cp -r "$out/." "$t/app/"
    cp "$pkg/install.sh" "$pkg/network-helper" "$pkg/sudoers" "$pkg/camwall.service" "$pkg/camwall.desktop" "$repo/LICENSE" "$t/"
    chmod 755 "$t/install.sh" "$t/network-helper" "$t/app/CamWall"
    tar -C "$tdir" -czf "$repo/dist/camwall-$version-linux-$arch.tar.gz" "camwall-$version-linux-$arch"
    rm -rf "$tdir"
    echo "built: dist/camwall_${version}_${deb_arch}.deb, dist/camwall-$version-linux-$arch.tar.gz"
  done
}

# Add-ons (NVR, AI): files in /opt/<name>, a <name> system account, the systemd unit; no helper, sudoers or menu entry.
build_addon() { # name exe csproj version dist-prefix
  name=$1; exe=$2; proj=$3; version=$4; prefix=$5
  src="$pkg/${name#camwall-}"
  for arch in x64 arm64; do
    deb_arch=$([ "$arch" = x64 ] && echo amd64 || echo arm64)
    out="$repo/dist/$prefix-linux-$arch"
    publish "$proj" "$out" "$arch" "publish-$prefix-linux-$arch"
    case "$name" in
      camwall-nvr) cp "$repo/packaging/nvr.config.example.json" "$out/config.example.json" ;;
      camwall-ai)  # the shim built here only runs on this machine's architecture; the Windows one never does
        rm -f "$out/memx_shim.dll"
        [ "$arch" = "$host_arch" ] || rm -f "$out/libmemx_shim.so" ;;
    esac

    # ---- .deb
    root=$(mktemp -d)
    mkdir -p "$root/DEBIAN" "$root/opt/$name" "$root/lib/systemd/system" "$root/usr/share/doc/$name"
    cp -r "$out/." "$root/opt/$name/"
    chmod 755 "$root/opt/$name/$exe"
    install -m 0644 "$src/$name.service" "$root/lib/systemd/system/$name.service"
    cp "$repo/LICENSE" "$root/usr/share/doc/$name/copyright"
    deb_size_control "$root" "$src/debian/control" "$version" "$deb_arch"
    for s in postinst prerm postrm; do install -m 0755 "$src/debian/$s" "$root/DEBIAN/$s"; done
    dpkg-deb --root-owner-group --build "$root" "$repo/dist/${name}_${version}_${deb_arch}.deb" >/dev/null
    rm -rf "$root"

    # ---- tarball (other systemd distributions)
    tdir=$(mktemp -d); t="$tdir/$name-$version-linux-$arch"
    mkdir -p "$t/app"
    cp -r "$out/." "$t/app/"
    cp "$src/install.sh" "$src/$name.service" "$repo/LICENSE" "$t/"
    chmod 755 "$t/install.sh" "$t/app/$exe"
    tar -C "$tdir" -czf "$repo/dist/$name-$version-linux-$arch.tar.gz" "$name-$version-linux-$arch"
    rm -rf "$tdir"
    echo "built: dist/${name}_${version}_${deb_arch}.deb, dist/$name-$version-linux-$arch.tar.gz"
  done
}

build_nvr() {
  proj="$repo/src/CamWall.Nvr/CamWall.Nvr.csproj"
  v=$(version_of "$proj" Version)
  build_addon camwall-nvr CamWallNVR "$proj" "$v" nvr
}

build_ai() {
  ai="$repo/src/CamWall.Ai"
  sh "$ai/tools/get-models.sh"
  shim="$repo/native/memx-shim"
  if [ "$(uname)" = Linux ] && [ -f /usr/include/memx/accl/MxAcclMT.h ] && command -v cmake >/dev/null; then
    { cmake -S "$shim" -B "$shim/build" -DCMAKE_BUILD_TYPE=Release >/dev/null && cmake --build "$shim/build" >/dev/null; } \
      || echo "memx-shim did not build: the MemryX backend will be unavailable."
  fi
  v=$(version_of "$ai/CamWall.Ai.csproj" InformationalVersion Version)
  build_addon camwall-ai CamWallAI "$ai/CamWall.Ai.csproj" "$v" ai
}

case "$product" in
  camwall) build_camwall ;;
  nvr) build_nvr ;;
  ai) build_ai ;;
  all) build_camwall; build_nvr; build_ai ;;
  *) echo "usage: sh packaging/linux/build.sh [camwall|nvr|ai|all]" >&2; exit 2 ;;
esac
