#!/bin/sh
# Installs homespool-printer.conf once the printer leaf cert exists. Waits up to 10s synchronously;
# if still missing, watches in the background and reloads nginx when the cert appears.
set -eu

CERT_DIR=/etc/nginx/printer-certs
LEAF="$CERT_DIR/printer-leaf.pem"
KEY="$CERT_DIR/printer-leaf.key.pem"
SOURCE=/etc/nginx/homespool-printer.conf
TARGET=/etc/nginx/conf.d/homespool-printer.conf

# Background watch timeout (covers slow first-boot migrations).
WATCH_SECONDS=600

WAITED=0
while [ ! -s "$LEAF" ] && [ "$WAITED" -lt 10 ]; do
    sleep 1
    WAITED=$((WAITED + 1))
done

if [ -s "$LEAF" ] && [ -s "$KEY" ]; then
    cp "$SOURCE" "$TARGET"
    echo "$0: serving the printer listener on 15443 with the leaf from $CERT_DIR."
    exit 0
fi

echo "$0: no printer leaf yet; nginx starts now and will pick one up if it appears."

(
    ELAPSED=0
    while [ ! -s "$LEAF" ] || [ ! -s "$KEY" ]; do
        if [ "$ELAPSED" -ge "$WATCH_SECONDS" ]; then
            echo "$0: still no printer leaf in $CERT_DIR after ${WATCH_SECONDS}s."
            echo "$0: the printer listener is NOT being served."
            echo "$0: that is expected when PrusaConnect:PrinterTls is false - printers then use"
            echo "$0: the application's own published port and this proxy stays out of their path."
            echo "$0: if printer TLS IS meant to be on, the application did not write a leaf; check"
            echo "$0: its log for the certificate it issues at startup, then restart this container."
            exit 0
        fi
        sleep 5
        ELAPSED=$((ELAPSED + 5))
    done

    cp "$SOURCE" "$TARGET"

    # Validate before reloading so a bad config is logged rather than silently ignored.
    if nginx -t 2>/dev/null; then
        nginx -s reload
        echo "$0: printer leaf appeared after ${ELAPSED}s; printer listener now served on 15443."
    else
        echo "$0: printer leaf appeared but the configuration does not validate; NOT reloading."
        nginx -t || true
    fi
) &

exit 0
