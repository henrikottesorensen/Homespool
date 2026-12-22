#!/bin/sh
# Obtain or renew a publicly-trusted certificate for every name in ACME_HOSTS, and restart the proxy
# only if one actually changed.
#
# Run daily from homespool-renew-cert.timer, and on most days it reads the certificates' dates and
# stops there, having started nothing but the proxy's image. lego is pulled and started only for a
# name whose certificate is missing or close
# enough to expiry that lego would renew it - see "Which names are due" below for why the decision
# is made here rather than left to lego. Comparing the certificates either side of a run is what
# keeps the proxy from being restarted by a run that renewed nothing.
#
# ONE RUN PER NAME, and this is the part that is easy to get wrong: lego names the files it writes
# after the FIRST domain it was given, so a single run naming three domains produces one certificate
# in one file. The other two names would find nothing under their own name and be served the
# self-signed certificate instead - working, warning in every browser, and with nothing anywhere
# saying why. A name at a time means each gets its own file, which is what the proxy looks for.
#
# NOTHING IS LINKED OR COPIED. lego writes into certificates/ inside the certificate volume, and
# that is where the proxy's 26-user-tls-servers.sh looks before it looks at the self-signed
# certificate beside it. Obtaining a certificate for a name is the whole of the work; making it the
# one that gets served happens by itself at the next proxy start.
#
# -f because the host list is split by an unquoted expansion below, and pathname expansion applies
# to whatever that produces: a `*` in ACME_HOSTS would otherwise become the names of the files
# sitting beside the compose file, each one then asked of a certificate authority as though it were
# a domain. Nothing here globs on purpose.
set -euf

# Where the compose file lives. Set by the systemd unit; the default is where install.sh puts a
# deployment that did not say otherwise.
COMPOSE_DIR="${COMPOSE_DIR:-/opt/homespool}"

# The uid the proxy runs as, and therefore the identity that has to be able to read a certificate
# for it to be worth anything. The certs service runs as this too, so everything below reads exactly
# as the proxy will.
NGINX_UID=101

cd "$COMPOSE_DIR"

compose() {
    docker compose --profile certs "$@"
}

# A shell in the certs service, which mounts the certificate volume at /certs and runs as the proxy's
# uid. Used rather than `docker run -v <volume>` so the volume's name is never written down: it is
# derived from the compose project, which is derived from the directory name, and a deployment in a
# differently-named directory would otherwise have this script quietly create and inspect an empty
# volume of its own.
#
# Its stderr is NOT discarded. A daemon that is down, a dns.env compose cannot open and a missing
# image all fail here, and the message is the only thing that says which; the journal is where the
# timer's output goes, and it is read exactly when something is wrong.
in_certs() {
    compose run --rm --entrypoint sh certs -c "$1"
}

# A shell in the proxy's image, as the user that serves the certificates. This is what answers the
# questions asked every day, because it is handed nothing: the certs service gets the DNS provider's
# token in its environment whatever it is started to do, so it is started only once something is
# due. --no-deps because the proxy declares depends_on, and a read must not start the application.
#
# Still under the certs profile, so compose opens dns.env on every run although no container here
# is given it: a credentials file that has gone missing fails the unit today, not on the day a
# certificate first needs it.
in_proxy() {
    compose run --rm --no-deps --entrypoint sh proxy -c "$1"
}

# Every issued certificate, hashed. Read as the proxy's uid deliberately: "root can read it" is not
# the question, "can nginx read it" is. A certificate this cannot read hashes to nothing, which shows
# up as a change below and, more importantly, as an empty verification afterwards.
fingerprint() {
    in_certs 'cd /certs/certificates 2>/dev/null && sha256sum ./*.crt 2>/dev/null | sort || true'
}

# What compose itself resolved, rather than this script parsing .env. The two are not reliably the
# same thing - compose applies defaults, and a value exported in the environment beats the file - and
# a list read one way and used another is the kind of disagreement that produces a certificate for a
# name nobody asked for.
#
# A failed read is not an empty answer. Both used to arrive here as "", and "" means "no ACME
# configured" and exits 0 - so a daemon error, or a dns.env the compose CLI could not open, left the
# unit green and the certificate to expire. The status is taken before anything is piped, because a
# pipeline reports its last command and `tr` does not fail.
#
# Nor is a proxy service that was never given the variable. compose.yaml sets it there, empty when
# .env has none, so UNSET means the compose file is older than this script - and reading that as
# "no ACME configured" would be the same green unit over an expiring certificate. `!` stands for
# unset because no list of names can be it.
if ! raw_hosts="$(in_proxy 'printf %s "${ACME_HOSTS-!}"')"; then
    echo "ERROR: could not read ACME_HOSTS through compose - not renewing, and not assuming it is empty." >&2
    exit 1
fi

if [ "$raw_hosts" = '!' ]; then
    echo "ERROR: the proxy service in $COMPOSE_DIR/compose.yaml does not carry ACME_HOSTS - not renewing." >&2
    echo "       This script is newer than that compose file. Update the checkout it came from." >&2
    exit 1
fi
acme_hosts="$(printf %s "$raw_hosts" | tr -d '\r')"

if [ -z "$acme_hosts" ]; then
    echo "ACME_HOSTS is empty - nothing to renew."
    echo "This deployment serves the self-signed certificates the proxy mints, which is a complete"
    echo "configuration. Set ACME_HOSTS in .env only if you have a name a public authority can verify."
    exit 0
fi

failed=0

OLD_IFS="$IFS"
IFS=';'
set -- $acme_hosts
IFS="$OLD_IFS"

# Checked once, here, and every loop below works from what this leaves in "$@". The verification pass
# splices each name into a shell command, where it becomes a file path, so a name outside the
# hostname character set has to be refused before it gets there - and a name outside it could not
# have been issued a certificate anyway, no authority would sign one, so nothing usable is lost.
# This is the test 16-user-server-names.envsh, 25-self-signed-certificate.sh, 26-user-tls-servers.sh
# and the expiry check apply, which is what makes it the same answer everywhere rather than a fifth
# opinion.
#
# A stray space around a semicolon is a typo, not a name, so it is trimmed rather than refused. The
# trim prints with printf, not echo: this runs under dash, whose echo reads backslash escapes, so
# `evil\0056com` would come out as `evil.com` - a name nobody wrote, asked of an authority, where
# the backslash should have been refused. The refusal prints with printf for the same reason, or it
# would name the rewritten host rather than the one in .env.
#
# Refused rather than fatal, for the reason the per-name failure below gives: one unusable name
# should not stop a second name from renewing. The unit still fails at the end, so the timer says so.
checked=''

for host in "$@"; do
    host="$(printf '%s' "$host" | tr -d '[:space:]')"
    [ -n "$host" ] || continue

    case "$host" in
        *[!A-Za-z0-9.-]* | .*)
            printf 'refusing %s from ACME_HOSTS - not a usable hostname\n' "$host" >&2
            failed=1
            continue
            ;;
    esac

    checked="$checked$host "
done

set -- $checked

# Which names are due. lego could answer this itself - `lego run` leaves a certificate alone until
# it is inside its renewal window - but asking it means pulling whatever its tag points at today
# and starting that with the DNS provider's token and every user-facing key, on some sixty days
# for each one a certificate is actually renewed. Read here instead, an image published under a
# hijacked tag has to be live on a day a renewal is due before it is ever given those secrets.
#
# Read in the proxy image, as the user that serves the certificates, for the reason the expiry
# check gives: "can nginx read it" is the question. One container for every name.
#
# A certificate answers only with its key beside it. A name whose key is missing or empty is being
# served the self-signed certificate whatever its dates say, and the verification at the end of this
# script runs over the due names alone - so a name not made due here is a name nothing looks at
# again until its dates run out.
#
# EVERY DOUBT IS "DUE". A name with no line in the answer, a date that does not parse, the proxy
# image failing to run at all: each sends the name to lego, which then decides for itself exactly
# as it did when it was asked every day. The gate can only ever skip a run it has positively shown
# to be unnecessary.
if raw_dates="$(in_proxy '
    for h in '"$*"'; do
        c="/etc/nginx/certs/certificates/$h.crt"
        k="/etc/nginx/certs/certificates/$h.key"
        [ -s "$c" ] || continue
        [ -s "$k" ] || continue
        s=$(openssl x509 -in "$c" -noout -startdate 2>/dev/null) || continue
        e=$(openssl x509 -in "$c" -noout -enddate 2>/dev/null) || continue
        echo "$h|${s#notBefore=}|${e#notAfter=}"
    done')"; then
    dates="$(printf %s "$raw_dates" | tr -d '\r')"
else
    echo "WARNING: could not read the certificates through the proxy image - treating every name as due" >&2
    dates=''
fi

# lego's own rule, with its margin taken whole. It renews once a third of the certificate's
# lifetime remains - half, for a certificate of ten days or less - moved up to five percent of the
# lifetime either way by a jitter derived from the serial number. 39 and 55 are those fractions
# plus the full five percent, so a name is never called "not due" here on a day lego would have
# renewed it; the price is a few days at the front of the window where lego is started and
# declines. A fraction rather than a count of days because the lifetime is the authority's to set,
# and a count right for ninety days is wrong for forty-five.
#
# This is the certificate's dates and nothing else. An authority can also ask for a renewal early
# (ACME Renewal Information), which lego hears only when it runs, so with this gate such a request
# waits for the window. So does a changed LEGO_PROFILE, which lego would otherwise act on at its
# next run. Either is answered by hand, and with LEGO_RENEW_FORCE=true, since a lego that has not
# been told anything by the authority still sees a certificate outside its window:
# `docker compose --profile certs run --rm -e LEGO_DOMAINS=<name> -e LEGO_RENEW_FORCE=true certs`.
now="$(date +%s)"
due=''

for host in "$@"; do
    line="$(printf '%s\n' "$dates" | awk -F'|' -v h="$host" '$1 == h { print $2 "|" $3; exit }')"
    not_before="${line%%|*}"
    not_after="${line#*|}"

    # The emptiness is tested first because `date -d ""` is not an error: it answers midnight today.
    if [ -z "$not_before" ] || [ -z "$not_after" ] \
        || ! start="$(date -d "$not_before" +%s 2>/dev/null)" \
        || ! end="$(date -d "$not_after" +%s 2>/dev/null)"; then
        echo "$host: no certificate and key the proxy can read - due"
        due="$due$host "
        continue
    fi

    lifetime=$((end - start))
    remaining=$((end - now))

    # Ten days as lego counts them: the lifetime rounded to whole days.
    if [ "$lifetime" -lt 907200 ]; then percent=55; else percent=39; fi

    if [ $((remaining * 100)) -lt $((lifetime * percent)) ]; then
        echo "$host: $((remaining / 86400)) days left of $((lifetime / 86400)) - due"
        due="$due$host "
    else
        echo "$host: $((remaining / 86400)) days left of $((lifetime / 86400)) - not due"
    fi
done

if [ -z "$due" ]; then
    echo "nothing is due - lego was neither pulled nor started"
    exit "$failed"
fi

set -- $due

# The current lego:v5, asked for once per run that has something to renew. compose.yaml floats the
# tag so that lego's releases arrive, but `compose run` never re-pulls a tag it already has, so
# without this the copy fetched on the first run would be the one used for the life of the machine.
#
# A failed pull is a warning, not a failure: the registry being unreachable today is no reason to let
# a certificate expire, and the copy already here renewed the last one. The run that follows reaches
# the certificate authority over the same network, so a real outage still fails the unit there.
if ! compose pull --quiet certs; then
    echo "WARNING: could not pull the current lego image - renewing with the one already here" >&2
fi

before="$(fingerprint)"

for host in "$@"; do
    echo "--- $host ---"

    # LEGO_DOMAINS overridden per name; everything else - the provider, the credentials, the
    # account - comes from the service definition and /etc/lego/dns.env.
    #
    # A failure here is recorded and the next name is still attempted: one name whose DNS provider
    # is misconfigured should not stop a second name from renewing, and the unit still fails at the
    # end so the timer reports it.
    if ! compose run --rm -e "LEGO_DOMAINS=$host" certs; then
        echo "FAILED to obtain or renew a certificate for $host" >&2
        failed=1
    fi
done

after="$(fingerprint)"

# Verify what the proxy will actually find, for every name that was due. This is the check
# that catches the quiet failures: a certificate written somewhere the proxy does not look, or
# written with ownership it cannot read. Both leave a deployment serving a self-signed certificate
# and reporting perfect health.
missing=''
for host in "$@"; do
    if ! in_certs "[ -s /certs/certificates/$host.crt ] && [ -s /certs/certificates/$host.key ]"; then
        missing="$missing$host "
    fi
done

if [ -n "$missing" ]; then
    echo "ERROR: uid $NGINX_UID cannot read a certificate for: $missing" >&2
    echo "       The proxy will serve the self-signed certificate for those names." >&2
    in_certs 'ls -l /certs /certs/certificates 2>&1' >&2 || true
    failed=1
fi

if [ "$before" != "$after" ]; then
    echo "certificates changed - restarting proxy"

    # A restart rather than a reload, because the server blocks themselves are rewritten at start:
    # 26-user-tls-servers.sh is what decides that a name is now served its issued certificate
    # instead of its self-signed one, and it runs from the entrypoint.
    docker compose restart proxy
else
    echo "no change"
fi

exit "$failed"
