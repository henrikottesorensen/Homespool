#!/bin/sh
# Runs after 25-self-signed-certificate.sh. Generates one TLS server block per name in
# USER_TLS_NAMES (preferring ACME certs over self-signed, applying HSTS=1 only to ACME certs).
set -eu

# Overridable via env for tests/user-tls-servers.test.sh.
CERT_DIR="${HOMESPOOL_CERT_DIR:-/etc/nginx/certs}"
ACME_DIR="$CERT_DIR/certificates"
CONF_DIR="${HOMESPOOL_CONF_DIR:-/etc/nginx/conf.d}"
BODY="${HOMESPOOL_TLS_BODY:-/etc/nginx/homespool-user-tls.conf}"

# Enable HSTS only on explicit HSTS=1 (applied to ACME-issued certs only; no includeSubDomains).
case "${HSTS:-}" in
    1) HSTS_ON=1 ;;
    *) HSTS_ON="" ;;
esac
HSTS_HEADER='add_header Strict-Transport-Security "max-age=63072000" always;'

NAMES="${USER_TLS_NAMES:-localhost}"
PREFIX=homespool-user-

# Regenerate from scratch so removed USER_HOSTS entries do not persist across container restarts.
rm -f "$CONF_DIR/$PREFIX"*.conf

if [ ! -f "$BODY" ]; then
    echo "$0: $BODY is missing - the proxy Dockerfile copies it into the image, so this image was not built from it." >&2
    echo "$0: no user-facing TLS listener will be configured." >&2
    exit 0
fi

written=0

# Split without globbing.
OLD_IFS="$IFS"
IFS=';'
set -f
set -- $NAMES
set +f
IFS="$OLD_IFS"

for host in "$@"; do
    # Re-validate as a backstop since $host becomes a file path and server_name.
    case "$host" in
        *[!A-Za-z0-9.-]* | .* | '')
            printf '%s: refusing %s - not a usable hostname\n' "$0" "$host" >&2
            continue
            ;;
    esac

    # Prefer ACME-issued certs in certificates/ over self-signed certs in CERT_DIR.
    hsts=""
    if [ -s "$ACME_DIR/$host.crt" ] && [ -s "$ACME_DIR/$host.key" ]; then
        crt="$ACME_DIR/$host.crt"
        key="$ACME_DIR/$host.key"
        [ -n "$HSTS_ON" ] && hsts="$HSTS_HEADER"
    elif [ -s "$CERT_DIR/$host.crt" ] && [ -s "$CERT_DIR/$host.key" ]; then
        crt="$CERT_DIR/$host.crt"
        key="$CERT_DIR/$host.key"
        if [ -n "$HSTS_ON" ]; then
            echo "$0: HSTS is set but $host has a self-signed certificate - not sent for this name." >&2
        fi
    else
        echo "$0: no certificate for $host - it will not be served over TLS." >&2
        continue
    fi

    cat > "$CONF_DIR/$PREFIX$host.conf" <<EOF
# Generated at container start by ${0##*/}. Edits here are lost on the next start - change
# homespool-user-tls.conf for the body, or USER_HOSTS in .env for which names exist.
server {
    listen 8443 ssl;
    http2 on;
    server_name $host;

    ssl_certificate     $crt;
    ssl_certificate_key $key;
    $hsts
    include $BODY;
}
EOF

    written=$((written + 1))
    echo "$0: $host served with ${crt#"$CERT_DIR/"}${hsts:+, HSTS on}"
done

if [ "$written" -eq 0 ]; then
    echo "$0: no name could be served over TLS. Check USER_HOSTS in .env." >&2
fi
