FROM ghcr.io/linuxserver/baseimage-alpine:3.20

ARG VERSION=dev
ARG BUILD_DATE

LABEL org.opencontainers.image.source="https://github.com/hardstylejunkie/radarr-fulldisc"
LABEL org.opencontainers.image.description="Radarr fork with native full-disc (BDMV/VIDEO_TS/ISO) support"
LABEL build_version="radarr-fulldisc version: ${VERSION} build-date: ${BUILD_DATE}"

ENV XDG_CONFIG_HOME="/config/xdg"

RUN apk add --no-cache icu-libs sqlite-libs libintl

COPY artifacts/Radarr.*.linux-musl-core-x64.tar.gz /tmp/radarr.tar.gz

# The literal "bin" directory name is load-bearing: DeploymentInfoProvider only reads
# package_info when the binary dir is named bin, and that is what pins UpdateMethod=docker
# (self-update structurally impossible) and Branch=fulldisc.
RUN mkdir -p /app/radarr/bin && \
    tar xzf /tmp/radarr.tar.gz -C /app/radarr/bin --strip-components=1 && \
    rm -rf /tmp/radarr.tar.gz /app/radarr/bin/Radarr.Update && \
    printf 'PackageVersion=%s\nPackageAuthor=hardstylejunkie\nUpdateMethod=docker\nBranch=fulldisc\n' "${VERSION}" > /app/radarr/package_info && \
    chmod -R u=rwX,go=rX /app/radarr && \
    chmod a+x /app/radarr/bin/Radarr && \
    if [ -f /app/radarr/bin/ffprobe ]; then chmod a+x /app/radarr/bin/ffprobe; fi

COPY root/ /

VOLUME /config
EXPOSE 7878
