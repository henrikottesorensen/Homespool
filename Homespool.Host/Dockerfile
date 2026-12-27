# Ubuntu 26.04 by name, because plain 10.0 is 24.04 and its OpenSSL 3.0: 3.5 is the first with ML-KEM,
# which outbound TLS then offers, and ML-DSA. build-and-test.yml's runners are the same release and move
# with this. Optional base digest is pinned by ./build.sh via tools/base-digest.sh.
ARG HOMESPOOL_BASE_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0-resolute
ARG HOMESPOOL_BASE_DIGEST=
FROM ${HOMESPOOL_BASE_IMAGE}${HOMESPOOL_BASE_DIGEST:+@${HOMESPOOL_BASE_DIGEST}} AS base
WORKDIR /app

# Pre-create mounted directories owned by $APP_UID so named volumes inherit ownership.
RUN mkdir -p /app/data /app/data/proxy-certificates && \
    chown $APP_UID /app/data /app/data/proxy-certificates

# curl (HEALTHCHECK), hwdata (USB camera names), sqlite3 (in-container repair with tools/carry-enrolment.sh).
# HOMESPOOL_APT_REFRESH is set to today's date by ./build.sh to refresh this layer daily.
ARG HOMESPOOL_APT_REFRESH=
RUN apt-get update && \
    DEBIAN_FRONTEND=noninteractive apt-get upgrade -y \
        -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold && \
    apt-get install -y --no-install-recommends curl hwdata sqlite3 && \
    rm -rf /var/lib/apt/lists/*

# Outbound TLS prefers P-384 to the 256-bit curves. OpenSSL ignores a file its configuration does not
# include, so the build proves the order: a server that prefers X25519 has to end up on P-384.
COPY ["Homespool.Host/openssl-groups.cnf", "/etc/ssl/openssl.conf.d/homespool-groups.cnf"]
RUN dir="$(mktemp -d)" && cd "$dir" && \
    openssl req -x509 -newkey rsa:2048 -nodes -keyout key -out cert -subj /CN=localhost -days 1 2>/dev/null && \
    { openssl s_server -accept 127.0.0.1:4433 -key key -cert cert -www -serverpref \
          -groups X25519:P-256:P-384 >server.log 2>&1 & } && \
    for attempt in 1 2 3 4 5 6 7 8 9 10; do \
        agreed="$(openssl s_client -connect 127.0.0.1:4433 </dev/null 2>&1 | grep 'Temp Key')" && break; sleep 1; \
    done; \
    kill $!; cd / && rm -rf "$dir"; \
    case "$agreed" in \
        *secp384r1*) echo "TLS key agreement: $agreed" ;; \
        *) echo "openssl-groups.cnf is not in effect: agreed '$agreed', not secp384r1" >&2; exit 1 ;; \
    esac
USER $APP_UID
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute AS build
# Node.js for ESLint and frontend libs during build (signing key pinned in gpg/nodesource.asc).
ARG NODE_MAJOR=24
COPY ["gpg/nodesource.asc", "/etc/apt/keyrings/nodesource.asc"]
RUN printf 'Types: deb\nURIs: https://deb.nodesource.com/node_%s.x/\nSuites: nodistro\nComponents: main\nSigned-By: /etc/apt/keyrings/nodesource.asc\n' \
        "$NODE_MAJOR" > /etc/apt/sources.list.d/nodesource.sources && \
    apt-get update && \
    apt-get install -y --no-install-recommends nodejs && \
    rm -rf /var/lib/apt/lists/* && \
    node --version && npm --version
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

# Restore NuGet packages on project manifests only (--use-current-runtime matches publish below).
COPY ["Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["Homespool.Host/Homespool.Host.csproj", "Homespool.Host/"]
COPY ["Homespool.Data/Homespool.Data.csproj", "Homespool.Data/"]
COPY ["Homespool.Model/Homespool.Model.csproj", "Homespool.Model/"]
COPY ["Homespool.Analysers/Homespool.Analysers.csproj", "Homespool.Analysers/"]
COPY ["Homespool.Analysers.CodeFixes/Homespool.Analysers.CodeFixes.csproj", "Homespool.Analysers.CodeFixes/"]
RUN dotnet restore "Homespool.Host/Homespool.Host.csproj" --use-current-runtime

# Install frontend/ESLint packages on lockfile layer.
COPY ["Homespool.Host/package.json", "Homespool.Host/package-lock.json", "Homespool.Host/"]
RUN cd Homespool.Host && npm ci --no-audit --no-fund
COPY . .
WORKDIR "/src/Homespool.Host"

# Commit and version stamped by ./build.sh (.git is excluded by .dockerignore).
# Declared after restore so cache stays warm when only the revision changes.
ARG HOMESPOOL_GITREF=
ARG HOMESPOOL_APP_VERSION=
ENV SourceRevisionId=$HOMESPOOL_GITREF
ENV MinVerVersionOverride=$HOMESPOOL_APP_VERSION
RUN dotnet build "./Homespool.Host.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
# Publish for current runtime (drops unused SQLitePCLRaw RIDs); keep framework-dependent, no apphost.
RUN dotnet publish "./Homespool.Host.csproj" -c $BUILD_CONFIGURATION -o /app/publish \
        /p:UseAppHost=false --use-current-runtime --self-contained false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .

# Override inherited base-image OCI labels; HOMESPOOL_IMAGE_BASE exposes base tag/digest to the app.
ARG HOMESPOOL_GITREF=
ARG HOMESPOOL_VERSION=
ARG HOMESPOOL_BASE_IMAGE
ARG HOMESPOOL_BASE_DIGEST
ENV HOMESPOOL_IMAGE_BASE=${HOMESPOOL_BASE_IMAGE}${HOMESPOOL_BASE_DIGEST:+@${HOMESPOOL_BASE_DIGEST}}
LABEL org.opencontainers.image.title="Homespool" \
      org.opencontainers.image.description="A self-hosted alternative to Prusa Connect." \
      org.opencontainers.image.source="https://github.com/henrikottesorensen/Homespool" \
      org.opencontainers.image.url="https://github.com/henrikottesorensen/Homespool" \
      org.opencontainers.image.revision="${HOMESPOOL_GITREF}" \
      org.opencontainers.image.version="${HOMESPOOL_VERSION}" \
      org.opencontainers.image.created="" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.base.name="${HOMESPOOL_BASE_IMAGE}" \
      org.opencontainers.image.base.digest="${HOMESPOOL_BASE_DIGEST}"

# Update-check metadata labels.
ARG HOMESPOOL_APT_REFRESH=
ARG HOMESPOOL_CONTEXT_PATH=
ARG HOMESPOOL_CONTEXT_TREE=
LABEL io.github.henrikottesorensen.homespool.packages.refreshed="${HOMESPOOL_APT_REFRESH}" \
      io.github.henrikottesorensen.homespool.context.path="${HOMESPOOL_CONTEXT_PATH}" \
      io.github.henrikottesorensen.homespool.context.tree="${HOMESPOOL_CONTEXT_TREE}"

# Liveness probe (do not use --location; --start-period covers slow first-boot EF migrations).
HEALTHCHECK --interval=30s --start-interval=5s --timeout=5s --start-period=120s --retries=3 \
    CMD curl --fail --silent --show-error --max-time 4 http://localhost:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "Homespool.Host.dll"]
