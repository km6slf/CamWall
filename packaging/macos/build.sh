#!/bin/sh
# Builds CamWall and its add-ons for macOS: tarballs for Apple silicon and Intel and, for CamWall when run ON a Mac,
# an installer .pkg.
#   sh packaging/macos/build.sh [camwall|nvr|ai|all]        (default: camwall)
#   camwall: dist/camwall-<v>-macos-<arch>.tar.gz (+ dist/CamWall-<v>-macos-<arch>.pkg on a Mac)
#   nvr:     dist/camwall-nvr-<v>-macos-<arch>.tar.gz
#   ai:      dist/camwall-ai-<v>-macos-<arch>.tar.gz (runs src/CamWall.Ai/tools/get-models.sh first)
# Signing for distribution (optional, needs an Apple Developer ID):
#   SIGN_APP="Developer ID Application: Your Name (TEAMID)" SIGN_PKG="Developer ID Installer: Your Name (TEAMID)" \
#   NOTARY_PROFILE=<notarytool keychain profile> sh packaging/macos/build.sh
set -eu
repo=$(cd "$(dirname "$0")/../.." && pwd)
pkg="$repo/packaging/macos"
product=${1:-camwall}
mkdir -p "$repo/dist"

version_of() { # csproj [property...]: first property found
  f=$1; shift
  for p in "$@"; do
    v=$(sed -n "s:.*<$p>\(.*\)</$p>.*:\1:p" "$f" | head -1)
    [ -n "$v" ] && { echo "$v"; return; }
  done
  echo "no version in $f" >&2; exit 1
}

publish() { # csproj out arch exe
  rm -rf "$2"
  dotnet publish "$1" -c Release -r "osx-$3" -o "$2" -nologo -v q
  if [ "$(uname)" = "Darwin" ] && [ -n "${SIGN_APP:-}" ]; then
    codesign --force --options runtime --timestamp --sign "$SIGN_APP" "$2/$4"
  fi
}

build_camwall() {
  version=$(version_of "$repo/src/CamWall/CamWall.csproj" Version)
  for arch in arm64 x64; do
    out="$repo/dist/osx-$arch"
    publish "$repo/src/CamWall/CamWall.csproj" "$out" "$arch" CamWall
    rm -rf "$out/tools/windows"

    # tarball
    t=$(mktemp -d); d="$t/camwall-$version-macos-$arch"
    mkdir -p "$d/app"; cp -R "$out/." "$d/app/"
    cp "$pkg/install.sh" "$pkg/org.camwall.camwall.plist" "$repo/LICENSE" "$d/"
    chmod 755 "$d/install.sh" "$d/app/CamWall"
    tar -C "$t" -czf "$repo/dist/camwall-$version-macos-$arch.tar.gz" "camwall-$version-macos-$arch"
    rm -rf "$t"
    echo "built: dist/camwall-$version-macos-$arch.tar.gz"

    # .pkg (pkgbuild/productsign exist only on macOS)
    if [ "$(uname)" = "Darwin" ]; then
      root=$(mktemp -d); scripts=$(mktemp -d)
      mkdir -p "$root/Library/CamWall" "$root/Library/LaunchDaemons"
      cp -R "$out/." "$root/Library/CamWall/"
      cp "$pkg/org.camwall.camwall.plist" "$root/Library/LaunchDaemons/"
      cp "$pkg/install.sh" "$scripts/postinstall"; chmod 755 "$scripts/postinstall"
      cp "$pkg/org.camwall.camwall.plist" "$scripts/"
      p="$repo/dist/CamWall-$version-macos-$arch.pkg"
      pkgbuild --root "$root" --scripts "$scripts" --identifier org.camwall.camwall --version "$version" --install-location / "$p.unsigned"
      if [ -n "${SIGN_PKG:-}" ]; then productsign --sign "$SIGN_PKG" "$p.unsigned" "$p"; rm "$p.unsigned"; else mv "$p.unsigned" "$p"; fi
      if [ -n "${NOTARY_PROFILE:-}" ]; then xcrun notarytool submit "$p" --keychain-profile "$NOTARY_PROFILE" --wait && xcrun stapler staple "$p"; fi
      rm -rf "$root" "$scripts"
      echo "built: $p"
    fi
  done
}

# Add-ons (NVR, AI): tarball with app/, install.sh, the launchd plist and the licence.
build_addon() { # name exe csproj version dist-prefix label
  name=$1; exe=$2; proj=$3; version=$4; prefix=$5; label=$6
  src="$pkg/${name#camwall-}"
  for arch in arm64 x64; do
    out="$repo/dist/$prefix-osx-$arch"
    publish "$proj" "$out" "$arch" "$exe"
    case "$name" in
      camwall-nvr) cp "$repo/packaging/nvr.config.example.json" "$out/config.example.json" ;;
      camwall-ai)  rm -f "$out/memx_shim.dll" "$out/libmemx_shim.so" ;;  # no MemryX runtime on macOS
    esac
    t=$(mktemp -d); d="$t/$name-$version-macos-$arch"
    mkdir -p "$d/app"; cp -R "$out/." "$d/app/"
    cp "$src/install.sh" "$src/$label.plist" "$repo/LICENSE" "$d/"
    chmod 755 "$d/install.sh" "$d/app/$exe"
    tar -C "$t" -czf "$repo/dist/$name-$version-macos-$arch.tar.gz" "$name-$version-macos-$arch"
    rm -rf "$t"
    echo "built: dist/$name-$version-macos-$arch.tar.gz"
  done
}

build_nvr() {
  proj="$repo/src/CamWall.Nvr/CamWall.Nvr.csproj"
  v=$(version_of "$proj" Version)
  build_addon camwall-nvr CamWallNVR "$proj" "$v" nvr org.camwall.nvr
}

build_ai() {
  ai="$repo/src/CamWall.Ai"
  sh "$ai/tools/get-models.sh"
  v=$(version_of "$ai/CamWall.Ai.csproj" InformationalVersion Version)
  build_addon camwall-ai CamWallAI "$ai/CamWall.Ai.csproj" "$v" ai org.camwall.ai
}

case "$product" in
  camwall) build_camwall ;;
  nvr) build_nvr ;;
  ai) build_ai ;;
  all) build_camwall; build_nvr; build_ai ;;
  *) echo "usage: sh packaging/macos/build.sh [camwall|nvr|ai|all]" >&2; exit 2 ;;
esac
