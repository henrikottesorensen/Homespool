#!/usr/bin/env bash
#
# Asks whether the printer listener still accepts what Prusa's newest firmware offers in a TLS
# handshake, and prints a Markdown table of what each release offers:
#
#   tools/check-firmware-tls.sh
#
# Buddy firmware compiles its TLS client down to one protocol, one curve and one ciphersuite, and
# nginx/homespool-printer.conf accepts a fixed list of each. The firmware's half moves without notice:
# 9.0.0 replaced the only ciphersuite, its release notes said the connection was faster, and a printer
# that took the update could no longer connect. Nothing in this repository changes when that happens,
# so nothing here fails until a printer does.
#
# The settings are read out of the listener's own configuration rather than written here as well, so
# there is one place to change them. Everything a release offers has to be accepted there. That is
# stricter than one shared suite and one shared curve, which is all a handshake needs, so that a
# stronger curve or a newer protocol is reported when firmware gains it and not only when it is all
# that is left.
#
# THE TEN NEWEST RELEASES, NOT THE LATEST ONE. Prusa publishes for several printer families at once,
# so the latest release is not the only current one. And a tag can be moved after its release is
# published, when the source follows the binaries: a release read once, on its first day, can pass on
# somebody else's source. Pre-releases count, because they are the early warning.
#
# Exits 0 when every release is accepted, 1 when one is not, and 2 when the question could not be
# answered - a source that did not load, or a header this can no longer read. A header that has moved
# or been rewritten is an unanswered question, never a pass.
#
# Everything is read through GitHub's API, the headers included. raw.githubusercontent.com serves the
# same files, but takes no notice of who asks and turns busy addresses away, which a hosted runner's
# often is.
#
# Needs curl and jq. GITHUB_TOKEN, when set, is sent to GitHub's API and nowhere else; without it the
# API allows sixty requests an hour from one address, and this makes eleven.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
listener="${1:-$repo_root/nginx/homespool-printer.conf}"
releases_checked=10

repository="prusa3d/Prusa-Firmware-Buddy"
header_path="include/mbedtls/cipher_config_ece.h"

die() {
    echo "$0: $1" >&2
    exit 2
}

for tool in curl jq; do
    command -v "$tool" >/dev/null 2>&1 || die "$tool is needed and is not on PATH"
done

[ -r "$listener" ] || die "cannot read $listener"

work="$(mktemp -d "${TMPDIR:-/tmp}/firmware-tls.XXXXXX")"
trap 'rm -rf "$work"' EXIT

# Fetches a path of the repository's API into a file, and prints the HTTP status when it could not.
# curl waits twice as long before each retry, so six of them ride out about a minute of an outage.
#
# The token goes in on standard input rather than as an argument, which every process on the machine
# can read.
fetch() {
    local config=""
    [ -z "${GITHUB_TOKEN:-}" ] || config="header = \"Authorization: Bearer $GITHUB_TOKEN\""

    printf '%s\n' "$config" |
        curl -fsSL --proto '=https' --retry 6 --retry-max-time 120 --max-time 30 --config - \
            -H "Accept: $2" -o "$3" -w '%{http_code}' \
            "https://api.github.com/repos/$repository/$1" > "$work/status" ||
        { cat "$work/status"; return 1; }
}

# The arguments of a directive, one use per line. Anchored to the start of the line, which leaves out
# the comments, where these names appear more often than they do in force.
directive() {
    sed -n -E "s/^[[:space:]]*$1[[:space:]]+([^;]*);.*/\1/p" "$listener"
}

# A directive that has to be there exactly once, because two would need this to know which one nginx
# uses.
single_directive() {
    local value
    value="$(directive "$1")"
    [ -n "$value" ] || die "$listener sets no $1"
    [ "$(printf '%s\n' "$value" | wc -l)" -eq 1 ] || die "$listener sets $1 more than once"
    printf '%s\n' "$value"
}

accepted_suites=" $(single_directive ssl_ciphers | tr ':' ' ') "
accepted_curves=" $(single_directive ssl_ecdh_curve | tr ':' ' ') "
accepted_protocols=" $(single_directive ssl_protocols) "

# Two caps, for ordinary responses and for the WebSocket. The larger is the one that has to fit.
largest_record=0
for name in ssl_buffer_size proxy_buffer_size; do
    size="$(single_directive "$name")"
    case "$size" in
        *[!0-9]*) die "$listener sets $name to '$size', which is not a number of bytes" ;;
    esac
    [ "$size" -le "$largest_record" ] || largest_record="$size"
done

# Every value #defined under a name matching the pattern, with a line continued by a backslash joined
# first. A definition that is commented out does not count; one inside an #if does, whichever way the
# condition goes, since some printer is built with it.
defined() {
    sed -e ':join' -e '/\\$/{N;s/\\\n/ /;b join' -e '}' "$work/header" |
        sed -n -E "s,^[[:space:]]*#[[:space:]]*define[[:space:]]+$1,\1,p" |
        sed -E 's,[[:space:]]*(//|/\*).*$,,'
}

# mbedTLS's name for a suite, as OpenSSL and so nginx spells it. A suite that is not listed keeps its
# own name, which no configuration accepts, so it is reported.
suite_name() {
    case "$1" in
        MBEDTLS_TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256) echo ECDHE-ECDSA-AES128-GCM-SHA256 ;;
        MBEDTLS_TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384) echo ECDHE-ECDSA-AES256-GCM-SHA384 ;;
        MBEDTLS_TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256) echo ECDHE-ECDSA-CHACHA20-POLY1305 ;;
        *) echo "$1" ;;
    esac
}

curve_name() {
    case "$1" in
        SECP256R1) echo prime256v1 ;;
        CURVE25519) echo X25519 ;;
        CURVE448) echo X448 ;;
        *) printf '%s\n' "$1" | tr '[:upper:]' '[:lower:]' ;;
    esac
}

protocol_name() {
    printf '%s\n' "$1" | sed -e 's/^TLS/TLSv/' -e 's/_/./'
}

problems="$work/problems"
: > "$problems"

problem() {
    printf -- '- **%s**: %s\n' "$tag" "$1" >> "$problems"
}

# Reports each of a release's values the listener does not accept.
require_accepted() {
    local what="$1" accepted="$2" value
    shift 2
    for value in "$@"; do
        case "$accepted" in
            *" $value "*) ;;
            *) problem "offers the $what \`$value\`, which the printer listener does not accept" ;;
        esac
    done
}

check_release() {
    local suites="" curves="" protocols="" value buffer status

    if ! status="$(fetch "contents/$header_path?ref=refs/tags/$tag" application/vnd.github.raw+json "$work/header")"; then
        [ "$status" != 404 ] || die "there is no $header_path at $tag; it has moved, and this check has to follow it"
        die "could not fetch $header_path at $tag (HTTP $status); GitHub may be unavailable"
    fi

    for value in $(defined 'MBEDTLS_SSL_CIPHERSUITES[[:space:]]+(.*)' | tr ',' ' '); do
        suites="$suites $(suite_name "$value")"
    done
    for value in $(defined 'MBEDTLS_ECP_DP_([A-Z0-9_]+)_ENABLED.*'); do
        curves="$curves $(curve_name "$value")"
    done
    for value in $(defined 'MBEDTLS_SSL_PROTO_(TLS[0-9_]+).*'); do
        protocols="$protocols $(protocol_name "$value")"
    done
    buffer="$(defined 'MBEDTLS_SSL_IN_CONTENT_LEN[[:space:]]+(.*)')"

    [ -n "$suites" ] || die "$header_path at $tag names no ciphersuite this can read"
    [ -n "$curves" ] || die "$header_path at $tag enables no curve this can read"
    [ -n "$protocols" ] || die "$header_path at $tag enables no protocol this can read"
    case "$buffer" in
        "" | *[!0-9]*) die "$header_path at $tag has no input buffer size this can read (got '$buffer')" ;;
    esac

    # Split on purpose: each is a list of words.
    # shellcheck disable=SC2086
    {
        require_accepted ciphersuite "$accepted_suites" $suites
        require_accepted curve "$accepted_curves" $curves
        require_accepted protocol "$accepted_protocols" $protocols
    }

    # The certificate, which no change to the listener's lists can answer for: printers trust an
    # authority on P-256, and replacing it takes a USB visit to every one of them.
    case "$curves " in
        *" prime256v1 "*) ;;
        *) problem "does not support P-256, the curve of the certificate every printer is given" ;;
    esac

    [ "$largest_record" -le "$buffer" ] ||
        problem "holds $buffer bytes of a TLS record, and the printer listener sends up to $largest_record"

    printf '| `%s` | %s | %s | %s | %s |\n' "$tag" "${protocols# }" "${curves# }" "${suites# }" "$buffer"
}

status="$(fetch "releases?per_page=100" application/vnd.github+json "$work/releases.json")" ||
    die "could not list the releases of $repository (HTTP $status)"

# Sorted here because GitHub orders releases by the date of the tagged commit, not of publication.
jq -r --argjson count "$releases_checked" \
    '[.[] | select(.draft | not)] | sort_by(.published_at) | reverse | .[:$count][].tag_name' \
    "$work/releases.json" > "$work/tags" || die "could not read the releases of $repository"

[ -s "$work/tags" ] || die "$repository lists no releases"

echo "| Firmware | Protocol | Curve | Ciphersuite | Record buffer |"
echo "|---|---|---|---|---|"

while IFS= read -r tag; do
    # It goes into a URL and into the summary.
    case "$tag" in
        "" | [!A-Za-z0-9]* | *[!A-Za-z0-9._-]*) die "a release is tagged '$tag', which is not a name this will fetch" ;;
    esac
    check_release
done < "$work/tags"

echo
if [ -s "$problems" ]; then
    echo "The printer listener does not match what these releases offer:"
    echo
    cat "$problems"
    exit 1
fi

echo "The printer listener accepts everything these releases offer."
