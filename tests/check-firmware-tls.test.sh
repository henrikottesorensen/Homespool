#!/usr/bin/env bash
#
# Tests for tools/check-firmware-tls.sh - that a release offering something the printer listener does
# not accept is reported, and that a source it cannot read is an error rather than a pass.
#
#   tests/check-firmware-tls.test.sh             # run them all
#   tests/check-firmware-tls.test.sh refuses     # run only tests whose name contains "refuses"
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# curl is a stub on PATH that answers from files: releases.json for the list and <tag>.h for a
# release's header, with 404 for a file that is not there and 503 for one named <file>.unavailable. As
# GitHub does, it wraps a header in JSON unless asked for the raw file. jq is real, because picking
# the releases is jq. The listener's configuration is written here, except in the one test that reads
# the real one, so that no test turns on which ciphersuites are deployed.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
script="$repo_root/tools/check-firmware-tls.sh"
filter="${1:-}"

passed=0
failed=0
scratch=""

cleanup() { [ -n "$scratch" ] && rm -rf "$scratch"; }
trap cleanup EXIT

fail() {
    failed=$((failed + 1))
    echo "  FAIL  $1"
    shift
    for line in "$@"; do echo "        $line"; done
}

assert_equals() {
    if [ "$1" = "$2" ]; then passed=$((passed + 1)); else fail "$3" "expected: $2" "actual:   $1"; fi
}

assert_contains() {
    case "$1" in
        *"$2"*) passed=$((passed + 1)) ;;
        *) fail "$3" "expected to contain: $2" "actual: $1" ;;
    esac
}

assert_lacks() {
    case "$1" in
        *"$2"*) fail "$3" "expected not to contain: $2" "actual: $1" ;;
        *) passed=$((passed + 1)) ;;
    esac
}

assert_status() {
    if [ "$1" = "$2" ]; then passed=$((passed + 1)); else fail "$3" "expected exit $2, got $1" "$stderr"; fi
}

aes=MBEDTLS_TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
chacha=MBEDTLS_TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256

test_case() {
    case "$1" in
        *"$filter"*) ;;
        *) return 1 ;;
    esac
    echo "- $1"
    cleanup
    scratch="$(cd "$(mktemp -d "${TMPDIR:-/tmp}/check-firmware-tls.XXXXXX")" && pwd)"
    mkdir -p "$scratch/bin"

    cat > "$scratch/bin/curl" <<'STUB'
#!/bin/sh
printf '%s\n' "$*" >> "$STUB_DIR/curl.log"
output=""
accept=""
while [ $# -gt 0 ]; do
    case "$1" in
        -o) output="$2"; shift ;;
        -H) accept="$2"; shift ;;
        --config) cat >> "$STUB_DIR/config.log"; shift ;;
        https://*) url="$1" ;;
    esac
    shift
done
case "$url" in
    https://api.github.com/repos/*/releases\?*) source="$STUB_DIR/releases.json" ;;
    https://api.github.com/repos/*/contents/include/mbedtls/cipher_config_ece.h\?ref=refs/tags/*)
        source="$STUB_DIR/${url##*/}.h"
        ;;
    *) source=/nonexistent ;;
esac
[ ! -f "$source.unavailable" ] || { printf 503; exit 22; }
[ -f "$source" ] || { printf 404; exit 22; }
printf 200
case "$url $accept" in
    */contents/*" Accept: application/vnd.github.raw+json") cat "$source" > "$output" ;;
    */contents/*) printf '{"encoding": "base64", "content": "I3ByYWdtYSBvbmNlCg=="}\n' > "$output" ;;
    *) cat "$source" > "$output" ;;
esac
STUB
    chmod 755 "$scratch/bin/curl"

    export PATH="$scratch/bin:$PATH" STUB_DIR="$scratch"
    unset GITHUB_TOKEN
    : > "$scratch/curl.log"
    : > "$scratch/config.log"
    echo '[]' > "$scratch/releases.json"
    listener "ECDHE-ECDSA-AES128-GCM-SHA256:ECDHE-ECDSA-CHACHA20-POLY1305"
    return 0
}

# The listener's configuration, comments that name the directives included.
listener() {
    cat > "$scratch/printer.conf" <<CONF
server {
    # ssl_ciphers         NOT-IN-FORCE;
    ssl_buffer_size     ${2:-1000};
    ssl_protocols       TLSv1.2;
    ssl_ciphers         $1;
    ssl_ecdh_curve      ${3:-prime256v1};
    location = /p/ws {
        proxy_buffer_size       ${4:-1000};
    }
}
CONF
}

# release <tag> <published> [draft]
release() {
    jq --arg tag "$1" --arg at "$2" --argjson draft "${3:-false}" \
        '. + [{tag_name: $tag, published_at: $at, draft: $draft, prerelease: false}]' \
        "$scratch/releases.json" > "$scratch/releases.next"
    mv "$scratch/releases.next" "$scratch/releases.json"
}

# header <tag> <suites> [curve define] [record buffer] [protocol define]
header() {
    cat > "$scratch/$1.h" <<HEADER
#pragma once
#define MBEDTLS_SSL_PROTO_${5:-TLS1_2}
#define MBEDTLS_ECP_DP_${3:-SECP256R1}_ENABLED
//#define MBEDTLS_ECP_DP_SECP521R1_ENABLED
#define MBEDTLS_SSL_CIPHERSUITES $2
#define MBEDTLS_SSL_OUT_CONTENT_LEN 512
#define MBEDTLS_SSL_IN_CONTENT_LEN  ${4:-1024}
HEADER
}

run() {
    output="$("$script" "${1:-$scratch/printer.conf}" 2> "$scratch/stderr")"
    status=$?
    stderr="$(cat "$scratch/stderr")"
    log="$(cat "$scratch/curl.log")"
}

if test_case "passes when every release's ciphersuite is accepted"; then
    release v8.0.3 2026-12-02T00:00:00Z
    release v9.0.0 2026-12-03T00:00:00Z
    header v8.0.3 "$aes"
    header v9.0.0 "$chacha"
    run
    assert_status "$status" 0 "accepted"
    assert_contains "$output" "| \`v9.0.0\` | TLSv1.2 | prime256v1 | ECDHE-ECDSA-CHACHA20-POLY1305 | 1024 |" "what the release offers"
    assert_contains "$output" "accepts everything" "the verdict"
fi

if test_case "reports a release whose only ciphersuite was replaced"; then
    listener "ECDHE-ECDSA-AES128-GCM-SHA256"
    release v8.0.3 2026-12-02T00:00:00Z
    release v9.0.0 2026-12-03T00:00:00Z
    header v8.0.3 "$aes"
    header v9.0.0 "$chacha"
    run
    assert_status "$status" 1 "not accepted"
    assert_contains "$output" "**v9.0.0**: offers the ciphersuite \`ECDHE-ECDSA-CHACHA20-POLY1305\`" "names the release and the suite"
    assert_lacks "$output" "**v8.0.3**" "a release that is accepted is not reported"
fi

if test_case "reports a ciphersuite it has no nginx name for"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 MBEDTLS_TLS_SOMETHING_NEW
    run
    assert_status "$status" 1 "not accepted"
    assert_contains "$output" "MBEDTLS_TLS_SOMETHING_NEW" "names it as firmware does"
fi

if test_case "reports a second ciphersuite, on a continued line"; then
    listener "ECDHE-ECDSA-AES128-GCM-SHA256"
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$aes, \\
    $chacha"
    run
    assert_status "$status" 1 "not accepted"
    assert_contains "$output" "ECDHE-ECDSA-CHACHA20-POLY1305\`, which" "the one on the second line"
fi

if test_case "reports a curve gained beside P-256, and accepts it once the listener does"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha"
    echo '    #define MBEDTLS_ECP_DP_SECP384R1_ENABLED' >> "$scratch/v10.0.0.h"
    run
    assert_status "$status" 1 "not accepted"
    assert_contains "$output" "offers the curve \`secp384r1\`" "names the curve"
    listener "ECDHE-ECDSA-CHACHA20-POLY1305" 1000 "secp384r1:prime256v1"
    run
    assert_status "$status" 0 "accepted"
fi

if test_case "knows X25519 and X448 by the names nginx gives them"; then
    listener "ECDHE-ECDSA-CHACHA20-POLY1305" 1000 "X25519:prime256v1:X448"
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha"
    echo '#define MBEDTLS_ECP_DP_CURVE25519_ENABLED' >> "$scratch/v10.0.0.h"
    echo '#define MBEDTLS_ECP_DP_CURVE448_ENABLED' >> "$scratch/v10.0.0.h"
    run
    assert_status "$status" 0 "accepted"
    assert_contains "$output" "prime256v1 X25519 X448" "both named in the table"
fi

if test_case "reports firmware without P-256, even when the listener accepts its curve"; then
    listener "ECDHE-ECDSA-CHACHA20-POLY1305" 1000 "secp384r1:prime256v1"
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha" SECP384R1
    run
    assert_status "$status" 1 "the certificate cannot be used"
    assert_contains "$output" "the curve of the certificate" "says what is wrong"
fi

if test_case "reports a protocol the listener does not speak"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha" SECP256R1 1024 TLS1_3
    run
    assert_status "$status" 1 "not accepted"
    assert_contains "$output" "offers the protocol \`TLSv1.3\`" "names the protocol"
fi

if test_case "reports a record buffer smaller than either cap, and not a larger one"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha" SECP256R1 512
    run
    assert_status "$status" 1 "too small"
    assert_contains "$output" "holds 512 bytes" "says how small"
    header v10.0.0 "$chacha" SECP256R1 4096
    run
    assert_status "$status" 0 "a larger buffer is fine"
    listener "ECDHE-ECDSA-CHACHA20-POLY1305" 1000 prime256v1 8192
    run
    assert_status "$status" 1 "the WebSocket's cap counts too"
fi

if test_case "reads the ten most recently published, drafts left out"; then
    for n in 01 02 03 04 05 06 07 08 09 10 11 12; do
        release "v1.$n" "2026-01-${n}T00:00:00Z"
        header "v1.$n" "$aes"
    done
    release v2.0 2026-02-01T00:00:00Z true
    run
    assert_status "$status" 0 "accepted, with no header for the draft"
    assert_contains "$log" "/v1.12" "the newest"
    assert_contains "$log" "/v1.03" "the tenth"
    assert_lacks "$log" "/v1.02" "not the eleventh"
fi

if test_case "a header that has moved is an error, not a pass"; then
    release v10.0.0 2027-01-01T00:00:00Z
    run
    assert_status "$status" 2 "unanswered"
    assert_contains "$stderr" "at v10.0.0; it has moved" "says which release, and that the file is gone"
    assert_lacks "$output" "accepts everything" "no verdict"
fi

if test_case "an outage is an error, not a pass, and is not called a moved header"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha"
    : > "$scratch/v10.0.0.h.unavailable"
    run
    assert_status "$status" 2 "unanswered"
    assert_contains "$stderr" "at v10.0.0 (HTTP 503)" "says which release, and what GitHub answered"
    assert_lacks "$stderr" "moved" "nothing about the header"
    assert_lacks "$output" "accepts everything" "no verdict"
fi

if test_case "a header it can no longer read is an error, not a pass"; then
    release v10.0.0 2027-01-01T00:00:00Z
    for gone in SSL_CIPHERSUITES ECP_DP_SECP256R1 SSL_PROTO SSL_IN_CONTENT_LEN; do
        header v10.0.0 "$chacha"
        grep -v "$gone" "$scratch/v10.0.0.h" > "$scratch/without"
        mv "$scratch/without" "$scratch/v10.0.0.h"
        run
        assert_status "$status" 2 "unanswered without $gone"
        assert_lacks "$output" "accepts everything" "no verdict without $gone"
    done
fi

if test_case "no releases, or a list that is not one, is an error"; then
    run
    assert_status "$status" 2 "an empty list"
    echo '{"message": "API rate limit exceeded"}' > "$scratch/releases.json"
    run
    assert_status "$status" 2 "a refusal"
    rm "$scratch/releases.json"
    run
    assert_status "$status" 2 "no answer"
fi

if test_case "a listener without one of the settings is an error"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha"
    for gone in ssl_ciphers ssl_ecdh_curve ssl_protocols ssl_buffer_size proxy_buffer_size; do
        listener "ECDHE-ECDSA-CHACHA20-POLY1305"
        grep -vE "^ +$gone" "$scratch/printer.conf" > "$scratch/without"
        run "$scratch/without"
        assert_status "$status" 2 "unanswered without $gone"
        assert_contains "$stderr" "sets no $gone" "names $gone"
    done
fi

if test_case "refuses a tag that is not a plain name, without fetching it"; then
    release '../../else/where' 2027-01-01T00:00:00Z
    run
    assert_status "$status" 2 "refused"
    assert_lacks "$log" "/contents/" "nothing is fetched"
fi

if test_case "the token goes to the API, and not as an argument"; then
    release v10.0.0 2027-01-01T00:00:00Z
    header v10.0.0 "$chacha"
    export GITHUB_TOKEN=not-a-real-token
    run
    assert_status "$status" 0 "accepted"
    assert_equals "$(sort -u "$scratch/config.log")" 'header = "Authorization: Bearer not-a-real-token"' "sent on standard input"
    assert_equals "$(grep -c . "$scratch/config.log")" 2 "with the list and with the header"
    assert_lacks "$log" "not-a-real-token" "never an argument"
fi

if test_case "the real listener's configuration can be read"; then
    release v8.0.3 2026-12-02T00:00:00Z
    header v8.0.3 "$aes"
    run "$repo_root/nginx/homespool-printer.conf"
    assert_status "$status" 0 "every setting is found, and firmware 8.x is accepted"
fi

echo
echo "passed: $passed  failed: $failed"
[ "$failed" -eq 0 ]
