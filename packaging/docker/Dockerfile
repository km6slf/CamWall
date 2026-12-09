# CamWall container image, built from a CamWall release on GitHub (x64 or ARM64, picked automatically).
#   docker build -t camwall https://github.com/km6slf/CamWall.git#main:packaging/docker
#   docker run -d --name camwall --network host -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
# Another release:  --build-arg VERSION=2.2.2      From your own build (dist/linux-*): use Dockerfile.local
# From source, no .NET needed on the host (e.g. before a release): use Dockerfile.src
# VERSION follows <Version> in src/CamWall/CamWall.csproj.
# GPU encoding: Intel/AMD add --device /dev/dri --group-add <render GID> --group-add <video GID>; NVIDIA add --gpus all
# (with the NVIDIA container toolkit). Debian trixie: older Mesa can't start current AMD (and some Intel) GPUs.
FROM debian:trixie-slim
ARG VERSION=2.2.2
ARG TARGETARCH
RUN set -eu \
 && apt-get update \
 && va=$([ "$(dpkg --print-architecture)" = amd64 ] && echo intel-media-va-driver || true) \
 && apt-get install -y --no-install-recommends ffmpeg mesa-va-drivers $va ca-certificates libssl3t64 zlib1g libstdc++6 \
      fonts-dejavu-core tzdata curl libcap2-bin \
 && arch=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo arm64 || echo x64) \
 && f="camwall-${VERSION}-linux-${arch}.tar.gz" && url="https://github.com/km6slf/CamWall/releases/download/v${VERSION}" \
 && curl -fsSL -o "/tmp/$f" "$url/$f" && curl -fsSL -o /tmp/SHA256SUMS.txt "$url/SHA256SUMS.txt" \
 && (cd /tmp && grep -E "[ *]$f\$" SHA256SUMS.txt | sha256sum -c -) \
 && tar -xzf "/tmp/$f" -C /tmp && rm -f "/tmp/$f" /tmp/SHA256SUMS.txt \
 && mv "/tmp/camwall-${VERSION}-linux-${arch}/app" /opt/camwall \
 && rm -rf /tmp/camwall-* \
 && setcap cap_net_bind_service=+ep /opt/camwall/CamWall \
 && apt-get purge -y curl libcap2-bin && apt-get autoremove -y && rm -rf /var/lib/apt/lists/* \
 && useradd --system --home-dir /var/lib/camwall --shell /usr/sbin/nologin camwall \
 && mkdir -p /var/lib/camwall && chown camwall:camwall /var/lib/camwall
ENV DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/camwall/.net \
    CAMWALL_HOME=/var/lib/camwall \
    NVIDIA_DRIVER_CAPABILITIES=video,compute,utility
USER camwall
VOLUME /var/lib/camwall
EXPOSE 8088
ENTRYPOINT ["/opt/camwall/CamWall"]
