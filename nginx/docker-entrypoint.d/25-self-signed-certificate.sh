#!/bin/sh
# Generates self-signed RSA-3072 certificates (one per name in USER_TLS_NAMES, plus a dummy cert
# for the default server). Never overwrites existing or ACME-issued certificates.
set -eu

CERT_DIR=/etc/nginx/certs
ACME_DIR="$CERT_DIR/certificates"
DEFAULT_NAME=default
DAYS=3650
# X.509 CN max length; longer hostnames omit CN and rely on SAN.
CN_MAX=64
NAMES="${USER_TLS_NAMES:-localhost}"

# Issue a self-signed certificate ($1=file stem, $2=SAN or empty for the dummy default cert).
issue() {
    stem="$1"
    san="$2"
    crt="$CERT_DIR/$stem.crt"
    key="$CERT_DIR/$stem.key"

    if [ "${#stem}" -le "$CN_MAX" ]; then
        subject="/CN=$stem"
    else
        subject="/"
        echo "$0: $stem is over $CN_MAX characters, issuing with no common name" >&2
    fi

    if [ -n "$san" ]; then
        openssl req -x509 -newkey rsa:3072 -sha256 -days "$DAYS" -nodes \
            -keyout "$key" -out "$crt" \
            -subj "$subject" \
            -addext "subjectAltName=$san" \
            2>/dev/null
    else
        openssl req -x509 -newkey rsa:3072 -sha256 -days "$DAYS" -nodes \
            -keyout "$key" -out "$crt" \
            -subj "$subject" \
            2>/dev/null
    fi

    chmod 600 "$key"
}

# Split without globbing.
OLD_IFS="$IFS"
IFS=';'
set -f
set -- $NAMES
set +f
IFS="$OLD_IFS"

for host in "$@"; do
    # Re-validate as a backstop since $host becomes a file path.
    case "$host" in
        *[!A-Za-z0-9.-]* | .* | '')
            printf '%s: refusing %s - not a usable hostname\n' "$0" "$host" >&2
            continue
            ;;
    esac

    if [ -s "$ACME_DIR/$host.crt" ] && [ -s "$ACME_DIR/$host.key" ]; then
        echo "$0: $host has an issued certificate in ${ACME_DIR##*/}/"
        continue
    fi

    if [ -s "$CERT_DIR/$host.crt" ] && [ -s "$CERT_DIR/$host.key" ]; then
        echo "$0: $host already has a certificate"
        continue
    fi

    # Browsers require IP: SAN for IPv4 literals and DNS: for hostnames.
    case "$host" in
        *[!0-9.]*) issue "$host" "DNS:$host" ;;
        *)         issue "$host" "IP:$host" ;;
    esac

    echo "$0: generated a self-signed certificate for $host, valid ten years."
done

if [ ! -s "$CERT_DIR/$DEFAULT_NAME.crt" ] || [ ! -s "$CERT_DIR/$DEFAULT_NAME.key" ]; then
    issue "$DEFAULT_NAME" ""
    echo "$0: generated a certificate for the default server, which matches no name by design."
fi

echo "$0: browsers will warn about any self-signed certificate above, because it is not trusted."
echo "$0: to use your own for a name, put <name>.crt and <name>.key in the homespool-proxy-certs"
echo "$0: volume - or let an ACME client write into its certificates/ directory - and restart."
