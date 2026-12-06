# CamWall in a container. Build the Linux app first (dist/linux-x64 or dist/linux-arm64), then from the repo root:
#   docker build -f packaging/docker/Dockerfile --build-arg ARCH=x64 -t camwall .
# Run with host networking (camera discovery, ONVIF and mDNS use multicast on the local network):
#   docker run -d --name camwall --network host -v camwall-data:/var/lib/camwall --restart unless-stopped camwall
FROM debian:bookworm-slim
ARG ARCH=x64
RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg ca-certificates libssl3 zlib1g libstdc++6 fonts-dejavu-core \
 && rm -rf /var/lib/apt/lists/* \
 && useradd --system --home-dir /var/lib/camwall --shell /usr/sbin/nologin camwall \
 && mkdir -p /var/lib/camwall && chown camwall:camwall /var/lib/camwall
COPY dist/linux-${ARCH}/ /opt/camwall/
ENV DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/camwall/.net \
    CAMWALL_HOME=/var/lib/camwall
USER camwall
VOLUME /var/lib/camwall
EXPOSE 8088
ENTRYPOINT ["/opt/camwall/CamWall"]
