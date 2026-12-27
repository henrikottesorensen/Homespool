#!/usr/bin/env bash
#
# Tests what the application image agrees with a TLS server: which key agreement group, from
# Homespool.Host/openssl-groups.cnf, and that a server with nothing better still gets a connection.
#
#   tests/image-tls.test.sh             # run them all
#   tests/image-tls.test.sh 256-bit     # run only tests whose name contains "256-bit"
#   HOMESPOOL_IMAGE=homespool:try tests/image-tls.test.sh
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# WHY THIS EXISTS. OpenSSL says nothing about a configuration file it does not read. If Ubuntu moved the
# directory the file is copied to, or the file stopped parsing as meant, every connection would still
# work and quietly go back to X25519, a 256-bit curve.
#
# Unlike the other suites here this one needs a daemon and the built image: it is the image's OpenSSL,
# with the image's configuration, that is being asked. The servers run inside it too, on loopback, and
# name their own groups, which overrides the configuration for them alone. The client is the openssl
# command, not .NET; both take their groups from the same configuration.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
filter="${1:-}"

# The name ./build.sh gave it, asked of compose because REGISTRY and HOMESPOOL_TAG in .env are part of it.
# A name written here would find nothing, or an older image from before they were set.
image="${HOMESPOOL_IMAGE:-$(docker compose -f "$repo_root/compose.yaml" config --images homespool)}"
if [ -z "$image" ]; then
    echo "$0: compose did not name the application's image; name one in HOMESPOOL_IMAGE" >&2
    exit 1
fi

passed=0
failed=0

# A failure and not a skip: CI builds the image in the step before, and a skip there would pass having
# checked nothing.
if ! docker image inspect "$image" >/dev/null 2>&1; then
    echo "$0: no image $image; build it with ./build.sh, or name one in HOMESPOOL_IMAGE" >&2
    exit 1
fi
echo "testing $image"

# What the image's client agrees with a server given these s_server arguments, as "protocol group" - TLS
# 1.2 names the curve on the same line as 1.3 does. Empty when there was no connection.
agreed_with() {
    docker run --rm --network none --entrypoint sh "$image" -c '
        cd "$(mktemp -d)" || exit 1
        openssl req -x509 -newkey rsa:2048 -nodes -keyout rsa.key -out rsa.crt \
            -subj /CN=localhost -days 1 2>/dev/null
        openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -keyout p256.key -out p256.crt \
            -subj /CN=localhost -days 1 2>/dev/null
        openssl s_server -accept 127.0.0.1:4433 -www "$@" >server.log 2>&1 &
        for attempt in 1 2 3 4 5 6 7 8 9 10; do
            answer="$(openssl s_client -connect 127.0.0.1:4433 </dev/null 2>&1)"
            case "$answer" in *"onnection refused"*) sleep 1 ;; *) break ;; esac
        done
        kill $!
        printf "%s\n" "$answer" | awk "
            /^New, TLS/                 { sub(/,\$/, \"\", \$2); protocol = \$2 }
            /Temp Key: /                { sub(/.*Temp Key: (ECDH, )?/, \"\"); sub(/,.*/, \"\"); group = \$0 }
            /Negotiated TLS1.3 group: / { sub(/.*group: /, \"\"); group = \$0 }
            END                         { if (protocol) print protocol, group }"
    ' sh "$@"
}

# expect <name> <protocol and group> <s_server arguments...>
expect() {
    local name="$1" expected="$2" actual
    shift 2
    [[ "$name" == *"$filter"* ]] || return 0

    actual="$(agreed_with "$@")"
    if [ "$actual" = "$expected" ]; then
        passed=$((passed + 1))
        echo "- $name"
    else
        failed=$((failed + 1))
        echo "  FAIL  $name"
        echo "        expected: $expected"
        echo "        actual:   ${actual:-no connection}"
    fi
}

expect "a server with the hybrid agrees the hybrid" "TLSv1.3 X25519MLKEM768" \
    -key rsa.key -cert rsa.crt -serverpref -groups X25519:X25519MLKEM768

# The one the order is for. OpenSSL's own order agrees X25519 here.
expect "a server that prefers X25519 but has P-384 agrees P-384" "TLSv1.3 secp384r1" \
    -key rsa.key -cert rsa.crt -serverpref -groups X25519:P-256:P-384

# No key share is sent for X448, so the server has to ask for it. OpenSSL's servers do, going by the
# client's order when they are not told to prefer their own.
expect "a server with X448 and no P-384 agrees X448" "TLSv1.3 X448" \
    -key rsa.key -cert rsa.crt -groups X25519:X448

# These two are why the 256-bit curves are last in the file and not left out of it.
expect "a server with only 256-bit curves still gets a connection" "TLSv1.3 X25519" \
    -key rsa.key -cert rsa.crt -groups X25519:P-256

expect "a TLS 1.2 server whose certificate is on P-256, a 256-bit curve, still gets a connection" \
    "TLSv1.2 secp384r1" -key p256.key -cert p256.crt -tls1_2 -groups X25519:P-256:P-384

echo
echo "passed: $passed  failed: $failed"
[ "$failed" -eq 0 ] && [ "$passed" -gt 0 ]
