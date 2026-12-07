# CamWall container image, built from a CamWall release on GitHub (x64 or ARM64, picked automatically).
#   docker build -t camwall https://github.com/km6slf/CamWall.git#main:packaging/docker
#   docker run -d --name camwall --network host -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
# Another release:  --build-arg VERSION=2.1.0      From your own build (dist/linux-*): use Dockerfile.local
FROM debian:bookworm-slim
ARG VERSION=2.1.0
ARG TARGETARCH
RUN set -eu \
 && apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg ca-certificates libssl3 zlib1g libstdc++6 fonts-dejavu-core curl libcap2-bin \
 && arch=$([ "${TARGETARCH:-amd64}" = "arm64" ] && echo arm64 || echo x64) \
 && curl -fsSL "https://github.com/km6slf/CamWall/releases/download/v${VERSION}/camwall-${VERSION}-linux-${arch}.tar.gz" | tar -xz -C /tmp \
 && mv "/tmp/camwall-${VERSION}-linux-${arch}/app" /opt/camwall \
 && rm -rf /tmp/camwall-* \
 && setcap cap_net_bind_service=+ep /opt/camwall/CamWall \
 && apt-get purge -y curl libcap2-bin && apt-get autoremove -y && rm -rf /var/lib/apt/lists/* \
 && useradd --system --home-dir /var/lib/camwall --shell /usr/sbin/nologin camwall \
 && mkdir -p /var/lib/camwall && chown camwall:camwall /var/lib/camwall
ENV DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/camwall/.net \
    CAMWALL_HOME=/var/lib/camwall
USER camwall
VOLUME /var/lib/camwall
EXPOSE 8088
ENTRYPOINT ["/opt/camwall/CamWall"]
