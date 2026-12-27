#!/usr/bin/env bash
#
# Tests what the proxy image agrees with a browser: ChaCha20 even when the client prefers AES, AES for a
# client with nothing else, and the post-quantum hybrid even when the client puts it last.
#
#   tests/proxy-tls.test.sh              # run them all
#   tests/proxy-tls.test.sh "TLS 1.2"    # run only tests whose name contains "TLS 1.2"
#   HOMESPOOL_PROXY_IMAGE=homespool-proxy:try tests/proxy-tls.test.sh
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# WHY THIS EXISTS. TLS 1.2 and TLS 1.3 take their order from two different directives, and neither says
# anything when it is not in force: every connection still works, on a cipher that costs a Raspberry Pi
# six times the CPU.
#
# Needs a daemon and the built image, like tests/image-tls.test.sh.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
filter="${1:-}"

# The name ./build.sh gave it. config --images lists what a service depends on as well, so it is picked
# out by name.
image="${HOMESPOOL_PROXY_IMAGE:-$(docker compose -f "$repo_root/compose.yaml" config --images proxy | grep -E '(^|/)homespool-proxy:')}"
if [ -z "$image" ] || ! docker image inspect "$image" >/dev/null 2>&1; then
    echo "$0: no proxy image '$image'; build it with ./build.sh, or name one in HOMESPOOL_PROXY_IMAGE" >&2
    exit 1
fi
echo "testing $image"

container="$(docker run --detach --rm --network none \
    --env USER_HOSTS=localhost --env HTTPS_PORT=443 --env REDIRECT_PORT_SUFFIX=auto \
    --env 'NGINX_ENVSUBST_FILTER=REDIRECT_PORT_SUFFIX|USER_SERVER_NAMES' "$image")" || exit 1
trap 'docker rm --force "$container" >/dev/null 2>&1' EXIT

# The cipher agreed for these s_client arguments, or nothing when there was no connection.
cipher_for() {
    docker exec "$container" openssl s_client -connect 127.0.0.1:8443 -servername localhost "$@" \
        </dev/null 2>/dev/null | sed -n 's/^New, TLS.*Cipher is \([A-Z].*\)$/\1/p' | head -1
}

# The same for the key agreement group. A hybrid is reported on another line than a curve is.
group_for() {
    docker exec "$container" openssl s_client -connect 127.0.0.1:8443 -servername localhost "$@" \
        </dev/null 2>/dev/null | sed -n -e 's/^Negotiated TLS1.3 group: //p' \
        -e 's/^.*Temp Key: \(ECDH, \)\{0,1\}\([^,]*\),.*$/\2/p' | head -1
}

for _ in $(seq 30); do
    [ -n "$(cipher_for)" ] && break
    sleep 1
done
if [ -z "$(cipher_for)" ]; then
    echo "$0: the proxy did not start answering on 8443" >&2
    docker logs "$container" 2>&1 | tail -20 >&2
    exit 1
fi

passed=0
failed=0

# expect <cipher_for or group_for> <name> <expected> <s_client arguments...>
expect() {
    local ask="$1" name="$2" expected="$3" actual
    shift 3
    [[ "$name" == *"$filter"* ]] || return 0

    actual="$("$ask" "$@")"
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

expect cipher_for "a TLS 1.3 client that prefers AES gets ChaCha20" TLS_CHACHA20_POLY1305_SHA256 \
    -tls1_3 -ciphersuites TLS_AES_128_GCM_SHA256:TLS_AES_256_GCM_SHA384:TLS_CHACHA20_POLY1305_SHA256

expect cipher_for "a TLS 1.2 client that prefers AES gets ChaCha20" ECDHE-RSA-CHACHA20-POLY1305 \
    -tls1_2 -cipher ECDHE-RSA-AES128-GCM-SHA256:ECDHE-RSA-CHACHA20-POLY1305

expect cipher_for "a TLS 1.3 client with only AES still gets a connection" TLS_AES_128_GCM_SHA256 \
    -tls1_3 -ciphersuites TLS_AES_128_GCM_SHA256

expect cipher_for "a TLS 1.2 client with only AES still gets a connection" ECDHE-RSA-AES256-GCM-SHA384 \
    -tls1_2 -cipher ECDHE-RSA-AES256-GCM-SHA384

expect group_for "a client that puts the hybrid last still gets it" X25519MLKEM768 \
    -tls1_3 -groups X25519:P-256:P-384:X25519MLKEM768

expect group_for "a client without the hybrid that puts X448 above P-384 gets P-384" secp384r1 \
    -tls1_3 -groups X25519:P-256:X448:P-384

echo
echo "passed: $passed  failed: $failed"
[ "$failed" -eq 0 ] && [ "$passed" -gt 0 ]
