# Unprivileged nginx (uid 101, Debian base). Optional digest is pinned by ./build.sh.
ARG HOMESPOOL_BASE_IMAGE=nginx/nginx-unprivileged:stable
ARG HOMESPOOL_BASE_DIGEST=
FROM ${HOMESPOOL_BASE_IMAGE}${HOMESPOOL_BASE_DIGEST:+@${HOMESPOOL_BASE_DIGEST}}

# Remove unused dynamic modules and curl, and verify required entrypoint tools remain.
USER root

RUN apt-get purge -y $(dpkg-query -W -f='${Package}\n' 'nginx-module-*') curl && \
    apt-get autoremove -y --purge && \
    for tool in nginx openssl hostname envsubst awk sed find getconf dpkg-query; do \
        command -v "$tool" >/dev/null || { echo "The package purge removed $tool" >&2; exit 1; }; \
    done

# Pre-create certs dir owned by uid 101 (so named volumes inherit ownership) and templates dir (0755).
RUN mkdir -p /etc/nginx/certs /etc/nginx/templates && \
    chown 101:101 /etc/nginx/certs && chmod 700 /etc/nginx/certs

USER 101

# Entrypoint hooks (ordering matters: 15/16 .envsh -> 20 envsubst -> 25 certs -> 26 TLS blocks).
COPY --chown=101:101 --chmod=755 docker-entrypoint.d/20-printer-listener.sh /docker-entrypoint.d/
COPY --chown=101:101 --chmod=755 docker-entrypoint.d/21-legacy-printer-listener.sh /docker-entrypoint.d/
COPY --chown=101:101 --chmod=755 docker-entrypoint.d/25-self-signed-certificate.sh /docker-entrypoint.d/
COPY --chown=101:101 --chmod=755 docker-entrypoint.d/26-user-tls-servers.sh /docker-entrypoint.d/
COPY --chown=101:101 --chmod=755 docker-entrypoint.d/15-redirect-port-suffix.envsh /docker-entrypoint.d/
COPY --chown=101:101 --chmod=755 docker-entrypoint.d/16-user-server-names.envsh /docker-entrypoint.d/

# Localized holding pages served while Homespool starts.
COPY --chown=101:101 --chmod=644 starting.html /usr/share/nginx/html/homespool-starting.html
COPY --chown=101:101 --chmod=644 starting.da.html /usr/share/nginx/html/homespool-starting.da.html

# Templates rendered into /etc/nginx/conf.d by 20-envsubst-on-templates.sh.
COPY --chmod=644 homespool.conf.template /etc/nginx/templates/default.conf.template
COPY --chmod=644 homespool-public-host.conf.template /etc/nginx/templates/00-public-host.conf.template

# Unconditional conf.d configs (00-access-log.conf must sort before server blocks).
COPY --chmod=644 homespool-access-log.conf /etc/nginx/conf.d/00-access-log.conf
COPY --chmod=644 homespool-http.conf /etc/nginx/conf.d/homespool-http.conf
COPY --chmod=644 homespool-transfer.conf /etc/nginx/conf.d/homespool-transfer.conf

# Include fragments and conditional printer listeners (installed into conf.d by hooks 20 and 21).
COPY --chmod=644 homespool-proxy.conf homespool-user-tls.conf homespool-health-access.conf /etc/nginx/
COPY --chmod=644 homespool-printer.conf homespool-legacy-printer.conf /etc/nginx/

EXPOSE 8080
EXPOSE 8443
EXPOSE 15443

# Override inherited base-image OCI labels; build args are stamped by ./build.sh.
ARG HOMESPOOL_GITREF=
ARG HOMESPOOL_VERSION=
ARG HOMESPOOL_BASE_IMAGE
ARG HOMESPOOL_BASE_DIGEST
LABEL org.opencontainers.image.title="Homespool proxy" \
      org.opencontainers.image.description="The reverse proxy in front of Homespool, a self-hosted alternative to Prusa Connect." \
      org.opencontainers.image.source="https://github.com/henrikottesorensen/Homespool" \
      org.opencontainers.image.url="https://github.com/henrikottesorensen/Homespool" \
      org.opencontainers.image.revision="${HOMESPOOL_GITREF}" \
      org.opencontainers.image.version="${HOMESPOOL_VERSION}" \
      org.opencontainers.image.created="" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.base.name="${HOMESPOOL_BASE_IMAGE}" \
      org.opencontainers.image.base.digest="${HOMESPOOL_BASE_DIGEST}" \
      maintainer=""

# Build context path and git tree used by update-check.
ARG HOMESPOOL_CONTEXT_PATH=
ARG HOMESPOOL_CONTEXT_TREE=
LABEL io.github.henrikottesorensen.homespool.context.path="${HOMESPOOL_CONTEXT_PATH}" \
      io.github.henrikottesorensen.homespool.context.tree="${HOMESPOOL_CONTEXT_TREE}"
