#!/bin/sh
# Builds CamWall for Linux: .deb packages and tarballs for x64 and ARM64 (Raspberry Pi 4/5 with 64-bit OS, etc.).
# Needs: .NET 10 SDK, dpkg-deb (Debian/Ubuntu, or WSL). Run from the repo root:   sh packaging/linux/build.sh
set -eu
repo=$(cd "$(dirname "$0")/../.." && pwd)
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/src/CamWall/CamWall.csproj" | head -1)
pkg="$repo/packaging/linux"
mkdir -p "$repo/dist"

for arch in x64 arm64; do
  deb_arch=$([ "$arch" = x64 ] && echo amd64 || echo arm64)
  out="$repo/dist/linux-$arch"
  rm -rf "$out"
  if [ -n "${PREBUILT:-}" ] && [ -d "$repo/dist/publish-linux-$arch" ]; then cp -r "$repo/dist/publish-linux-$arch" "$out"
  else dotnet publish "$repo/src/CamWall/CamWall.csproj" -c Release -r "linux-$arch" -o "$out" -nologo -v q; fi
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
  size=$(du -sk "$root" | cut -f1)
  sed -e "s/@VERSION@/$version/" -e "s/@ARCH@/$deb_arch/" -e "s/@SIZE@/$size/" "$pkg/debian/control" > "$root/DEBIAN/control"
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
