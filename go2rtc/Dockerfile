# go2rtc camera sidecar built from released source (tag verified against commit).
# Base/builder digests and Go module versions are resolved by ./build.sh.
ARG HOMESPOOL_BASE_IMAGE=alpine:3
ARG HOMESPOOL_BASE_DIGEST=
ARG GO2RTC_VERSION=v1.11.0
ARG GO2RTC_COMMIT=085d6ab6dbccc86b41f6416ff6dd072ed557ca72

ARG HOMESPOOL_BUILDER_IMAGE=golang:1-alpine
ARG HOMESPOOL_BUILDER_DIGEST=

# Go modules upgraded beyond go2rtc's go.mod (resolved by tools/go-module-versions.sh).
ARG GO2RTC_UPDATED_MODULES="golang.org/x/crypto golang.org/x/net"
ARG GO2RTC_MODULE_VERSIONS=

# Cross-compiled on the build host (CGO_ENABLED=0).
FROM --platform=$BUILDPLATFORM ${HOMESPOOL_BUILDER_IMAGE}${HOMESPOOL_BUILDER_DIGEST:+@${HOMESPOOL_BUILDER_DIGEST}} AS build
ARG TARGETOS
ARG TARGETARCH
ARG GO2RTC_VERSION
ARG GO2RTC_COMMIT
ARG GO2RTC_UPDATED_MODULES
ARG GO2RTC_MODULE_VERSIONS

RUN apk add --no-cache git

WORKDIR /src
RUN git clone --quiet --depth 1 --branch "$GO2RTC_VERSION" https://github.com/AlexxIT/go2rtc.git .
RUN actual="$(git rev-parse HEAD)" && \
    if [ "$actual" != "$GO2RTC_COMMIT" ]; then \
        echo "go2rtc $GO2RTC_VERSION is $actual, not $GO2RTC_COMMIT" >&2; exit 1; \
    fi

# Apply local patches in order (each patch header documents its fix; list every patch explicitly).
COPY patches/0001-Add-missing-Huffman-tables-to-MJPEG-streams.patch /patches/
RUN git apply --verbose /patches/0001-Add-missing-Huffman-tables-to-MJPEG-streams.patch
COPY patches/0002-Patch-into-an-empty-or-flow-style-parent.patch /patches/
RUN git apply --verbose /patches/0002-Patch-into-an-empty-or-flow-style-parent.patch
COPY patches/0003-Merge-a-config-PATCH-into-an-empty-config-file.patch /patches/
RUN git apply --verbose /patches/0003-Merge-a-config-PATCH-into-an-empty-config-file.patch
COPY patches/0004-Break-lines-where-yaml.v3-does-when-splicing-the-config.patch /patches/
RUN git apply --verbose /patches/0004-Break-lines-where-yaml.v3-does-when-splicing-the-config.patch
COPY patches/0005-Refuse-every-request-when-the-API-password-is-empty.patch /patches/
RUN git apply --verbose /patches/0005-Refuse-every-request-when-the-API-password-is-empty.patch
COPY patches/0006-Keep-the-WebRTC-handshake-off-256-bit-curves.patch /patches/
RUN git apply --verbose /patches/0006-Keep-the-WebRTC-handshake-off-256-bit-curves.patch
COPY patches/0007-Release-an-offer-that-is-refused.patch /patches/
RUN git apply --verbose /patches/0007-Release-an-offer-that-is-refused.patch
COPY patches/0008-streams-don-t-stop-a-failed-producer-after-an-obsole.patch /patches/
RUN git apply --verbose /patches/0008-streams-don-t-stop-a-failed-producer-after-an-obsole.patch

# Upgrade selected Go modules (pinned via GO2RTC_MODULE_VERSIONS by ./build.sh, or @latest locally).
ENV GOTOOLCHAIN=local CGO_ENABLED=0
RUN go get ${GO2RTC_MODULE_VERSIONS:-$(for module in $GO2RTC_UPDATED_MODULES; do \
                                        printf '%s@latest ' "$module"; done)}

# Run regression tests for the local patches.
RUN go test ./pkg/mjpeg/ ./pkg/yaml/ ./internal/api/ ./pkg/onvif/ ./pkg/webrtc/ ./internal/webrtc/ ./internal/streams/

RUN GOOS="$TARGETOS" GOARCH="$TARGETARCH" go build -trimpath -ldflags "-s -w" -o /out/go2rtc .

FROM ${HOMESPOOL_BASE_IMAGE}${HOMESPOOL_BASE_DIGEST:+@${HOMESPOOL_BASE_DIGEST}}

# ffmpeg (USB cameras/transcoding) and tini (reaps ffmpeg children).
# HOMESPOOL_PACKAGE_REFRESH is set to today's date by ./build.sh to refresh this layer daily.
ARG HOMESPOOL_PACKAGE_REFRESH=
RUN apk upgrade --no-cache && \
    apk add --no-cache ffmpeg tini

COPY --from=build /out/go2rtc /usr/local/bin/go2rtc

WORKDIR /config
# Non-root user; compose.yaml sets the host's numeric video GID.
USER 65532

EXPOSE 1984 8554 8555 8555/udp
ENTRYPOINT ["/sbin/tini", "--"]
CMD ["go2rtc", "-config", "/config/go2rtc.yaml"]

# OCI and update-check metadata labels.
ARG HOMESPOOL_GITREF=
ARG HOMESPOOL_VERSION=
ARG HOMESPOOL_BASE_IMAGE
ARG HOMESPOOL_BASE_DIGEST
ARG GO2RTC_VERSION
ARG GO2RTC_COMMIT
ARG HOMESPOOL_BUILDER_IMAGE
ARG HOMESPOOL_BUILDER_DIGEST
ARG GO2RTC_MODULE_VERSIONS
ARG HOMESPOOL_CONTEXT_PATH=
ARG HOMESPOOL_CONTEXT_TREE=
LABEL org.opencontainers.image.title="Homespool camera sidecar" \
      org.opencontainers.image.description="go2rtc ${GO2RTC_VERSION} (${GO2RTC_COMMIT}) with the fixes in go2rtc/patches, built from source for Homespool, a self-hosted alternative to Prusa Connect." \
      org.opencontainers.image.source="https://github.com/henrikottesorensen/Homespool" \
      org.opencontainers.image.url="https://github.com/henrikottesorensen/Homespool" \
      org.opencontainers.image.revision="${HOMESPOOL_GITREF}" \
      org.opencontainers.image.version="${HOMESPOOL_VERSION}" \
      org.opencontainers.image.created="" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.base.name="${HOMESPOOL_BASE_IMAGE}" \
      org.opencontainers.image.base.digest="${HOMESPOOL_BASE_DIGEST}"

LABEL io.github.henrikottesorensen.homespool.builder.name="${HOMESPOOL_BUILDER_IMAGE}" \
      io.github.henrikottesorensen.homespool.builder.digest="${HOMESPOOL_BUILDER_DIGEST}" \
      io.github.henrikottesorensen.homespool.go.modules="${GO2RTC_MODULE_VERSIONS}" \
      io.github.henrikottesorensen.homespool.go2rtc.version="${GO2RTC_VERSION}" \
      io.github.henrikottesorensen.homespool.go2rtc.commit="${GO2RTC_COMMIT}" \
      io.github.henrikottesorensen.homespool.packages.refreshed="${HOMESPOOL_PACKAGE_REFRESH}" \
      io.github.henrikottesorensen.homespool.context.path="${HOMESPOOL_CONTEXT_PATH}" \
      io.github.henrikottesorensen.homespool.context.tree="${HOMESPOOL_CONTEXT_TREE}"
