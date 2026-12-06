#!/bin/sh
# Builds CamWall for macOS: a tarball for Apple silicon and Intel and, when run ON a Mac, an installer .pkg.
#   sh packaging/macos/build.sh
# Signing for distribution (optional, needs an Apple Developer ID):
#   SIGN_APP="Developer ID Application: Your Name (TEAMID)" SIGN_PKG="Developer ID Installer: Your Name (TEAMID)" \
#   NOTARY_PROFILE=<notarytool keychain profile> sh packaging/macos/build.sh
set -eu
repo=$(cd "$(dirname "$0")/../.." && pwd)
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/src/CamWall/CamWall.csproj" | head -1)
pkg="$repo/packaging/macos"
mkdir -p "$repo/dist"

for arch in arm64 x64; do
  out="$repo/dist/osx-$arch"
  rm -rf "$out"
  dotnet publish "$repo/src/CamWall/CamWall.csproj" -c Release -r "osx-$arch" -o "$out" -nologo -v q
  rm -rf "$out/tools/windows"
  if [ "$(uname)" = "Darwin" ] && [ -n "${SIGN_APP:-}" ]; then
    codesign --force --options runtime --timestamp --sign "$SIGN_APP" "$out/CamWall"
  fi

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
