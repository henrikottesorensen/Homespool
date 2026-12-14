#!/usr/bin/env bash
#
# Tests for acme/homespool-renew-cert.sh - which names it will act on, which of those are due, and
# which it refuses before they reach a shell.
#
#   tests/acme-renew-cert.test.sh               # run them all
#   tests/acme-renew-cert.test.sh hostile       # run only tests whose name contains "hostile"
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# The script is RUN, not sourced, under dash where there is one, exactly as the systemd unit runs
# it. It talks to the world only through `docker`, so a stub of that on PATH is the whole harness:
# every invocation is recorded, and the four reads the script makes are answered from the
# environment. COMPOSE_DIR points at a scratch directory, so nothing here touches a deployment.
#
# THE VERIFICATION PAYLOAD IS RECORDED AND NEVER EVALUATED. The string the script builds for
# `sh -c` is what most of these cases are about, and a stub that ran it would be running the
# injection these tests exist to prove is not constructed.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
script="$repo_root/acme/homespool-renew-cert.sh"
filter="${1:-}"

if command -v dash >/dev/null 2>&1; then
    posix_sh="$(command -v dash)"
elif [ "${BASH_VERSINFO[0]:-0}" -ge 4 ]; then
    posix_sh="$BASH"
else
    echo "SKIP  tests/acme-renew-cert.test.sh: needs dash or bash 4+ to run the script under test."
    exit 0
fi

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

assert_contains() {
    case "$1" in
        *"$2"*) passed=$((passed + 1)) ;;
        *) fail "$3" "expected to contain: $2" "actual: $1" ;;
    esac
}

assert_not_contains() {
    case "$1" in
        *"$2"*) fail "$3" "expected NOT to contain: $2" "actual: $1" ;;
        *) passed=$((passed + 1)) ;;
    esac
}

assert_status() {
    if [ "$1" = "$2" ]; then
        passed=$((passed + 1))
    else
        fail "$3" "expected exit $2, got $1"
    fi
}

test_case() {
    case "$1" in
        *"$filter"*) ;;
        *) return 1 ;;
    esac
    echo "- $1"
    cleanup
    cert_dir=''
    scratch="$(mktemp -d "${TMPDIR:-/tmp}/acme-renew.XXXXXX")"
    mkdir -p "$scratch/bin" "$scratch/compose"

    # The deployment directory the script cds into. A compose file and something that looks like a
    # key sit beside it, so a case can prove a glob in ACME_HOSTS does not become their names.
    printf '# compose\n' > "$scratch/compose/compose.yaml"
    printf 'x\n' > "$scratch/compose/secret.pem"

    cat > "$scratch/bin/docker" <<'STUB'
#!/bin/sh
# Every invocation, flattened, for assertions about what was asked of the daemon.
printf '%s\n' "$*" >> "$STUB_LOG"

# A registry that cannot be reached, for the case that asks for one.
case " $* " in
    *" pull "*) [ -n "${STUB_PULL_FAILS:-}" ] && exit 1 ;;
esac

# The `-c` payload is the last argument when there is one.
payload=''
for a in "$@"; do payload="$a"; done

case "$payload" in
    'printf %s "${ACME_HOSTS-!}"')
        # A daemon that errors, or a dns.env compose cannot open: nothing on stdout, a message on
        # stderr, a failing status - which must not be mistaken for an empty ACME_HOSTS.
        if [ -n "${STUB_HOSTS_FAIL:-}" ]; then
            echo "permission denied reading /etc/lego/dns.env" >&2
            exit 1
        fi
        printf %s "$STUB_ACME_HOSTS"
        ;;
    'cd /certs/certificates'*)
        # The fingerprint, taken either side of the run. The same answer both times unless the case
        # asked for a change, which is what decides whether the proxy is restarted.
        calls=0
        [ -f "$STUB_DIR/fingerprints" ] && calls="$(cat "$STUB_DIR/fingerprints")"
        calls=$((calls + 1))
        printf %s "$calls" > "$STUB_DIR/fingerprints"
        if [ -n "${STUB_CERTS_CHANGE:-}" ] && [ "$calls" -gt 1 ]; then
            echo "after"
        else
            echo "before"
        fi
        ;;
    *'/etc/nginx/certs/certificates/'*)
        # The dates of each certificate, read through the proxy image to decide which names are due.
        # Recorded like the verification below, because names are spliced into this one too. No
        # answer unless the case gives one, and a name with no answer is due - so a case that is
        # not about the gate renews every name it passes.
        printf '%s\n' "$payload" >> "$STUB_VERIFY_LOG"
        if [ -n "${STUB_DATES_FAIL:-}" ]; then
            echo "no such service: proxy" >&2
            exit 1
        fi
        # The one payload a case may ask to have RUN, against a directory of real certificates
        # standing in for the proxy's: what it prints decides which names are skipped, and only
        # running it shows that. A case does this with ordinary names only.
        if [ -n "${STUB_CERT_DIR:-}" ]; then
            printf '%s\n' "$payload" | sed "s#/etc/nginx/certs/certificates#$STUB_CERT_DIR#g" | sh
            exit 0
        fi
        printf %s "${STUB_DATES:-}"
        ;;
    '[ -s /certs/certificates/'*)
        # Recorded, deliberately not run. Reported as present, so a case that is not about the
        # verification does not also trip the missing-certificate branch.
        printf '%s\n' "$payload" >> "$STUB_VERIFY_LOG"
        ;;
esac

exit 0
STUB
    chmod +x "$scratch/bin/docker"
    return 0
}

# Runs the renewal with the given ACME_HOSTS, capturing stdout and stderr together and the status.
renew() {
    out="$(
        PATH="$scratch/bin:$PATH" \
        COMPOSE_DIR="$scratch/compose" \
        STUB_DIR="$scratch" \
        STUB_LOG="$scratch/docker.log" \
        STUB_VERIFY_LOG="$scratch/verify.log" \
        STUB_ACME_HOSTS="$1" \
        STUB_CERTS_CHANGE="${2:-}" \
        STUB_PULL_FAILS="${3:-}" \
        STUB_HOSTS_FAIL="${4:-}" \
        STUB_DATES="${5:-}" \
        STUB_DATES_FAIL="${6:-}" \
        STUB_CERT_DIR="${cert_dir:-}" \
            "$posix_sh" "$script" 2>&1
    )"
    status=$?
}

# One line of the proxy's answer: a certificate for $1 issued $2 days ago and expiring in $3, in the
# form openssl prints its dates. A minute is taken off the remaining time so that "36 days left" is
# a certificate strictly inside its thirty-sixth day whatever second the script reads the clock.
issued() {
    printf '%s|%s|%s\n' "$1" \
        "$(date -u -d "-$2 days" '+%b %e %H:%M:%S %Y GMT')" \
        "$(date -u -d "+$3 days -1 minute" '+%b %e %H:%M:%S %Y GMT')"
}

# A real self-signed certificate and key for $1 in the scratch certificate directory, valid for $2
# days from now, and the directory handed to the stub so the dates are read from it by the script's
# own snippet.
real_certificate() {
    cert_dir="$scratch/certificates"
    mkdir -p "$cert_dir"
    openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days "$2" \
        -subj "/CN=$1" -keyout "$cert_dir/$1.key" -out "$cert_dir/$1.crt" > /dev/null 2>&1
}

asked()    { cat "$scratch/docker.log" 2>/dev/null; }
verified() { cat "$scratch/verify.log" 2>/dev/null; }

if test_case "an ordinary name is issued once, verified, and nothing is restarted when it has not changed"; then
    renew "homespool.example.com"
    assert_status "$status" 0 "a clean run succeeds"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "the name is asked for"
    assert_contains "$(verified)" "/certs/certificates/homespool.example.com.crt" "and verified afterwards"
    assert_not_contains "$(asked)" "restart proxy" "an unchanged certificate does not restart the proxy"
    assert_contains "$out" "no change" "and says so"
fi

if test_case "a certificate that actually changed restarts the proxy"; then
    renew "homespool.example.com" 1
    assert_status "$status" 0 "the run still succeeds"
    assert_contains "$(asked)" "restart proxy" "the proxy is restarted"
    assert_contains "$out" "certificates changed" "and says why"
fi

if test_case "a name that is due has the lego image pulled before it is renewed"; then
    # compose.yaml floats lego on its major, and `compose run` never re-pulls a tag it already has -
    # so without this the first lego:v5 the machine fetched is the one it runs for good.
    renew "homespool.example.com"
    pull_line="$(grep -n -- "pull --quiet certs" "$scratch/docker.log" | head -1 | cut -d: -f1)"
    run_line="$(grep -n -- "LEGO_DOMAINS=" "$scratch/docker.log" | head -1 | cut -d: -f1)"
    if [ -n "$pull_line" ] && [ -n "$run_line" ] && [ "$pull_line" -lt "$run_line" ]; then
        passed=$((passed + 1))
    else
        fail "the pull comes before the first run" "pull at line ${pull_line:-none}, run at line ${run_line:-none}"
    fi
    assert_contains "$(asked)" "--profile certs pull --quiet certs" "through the certs profile, which is where the service lives"
fi

if test_case "a certificate that is not due pulls nothing and starts no lego"; then
    # The point of the gate: the image that is handed the DNS token and the keys is not fetched
    # afresh, or run, on a day there is nothing for it to do.
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 30 60)"
    assert_status "$status" 0 "nothing to do is a clean run"
    assert_not_contains "$(asked)" "pull" "the image is not pulled"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "and lego is not started"
    assert_not_contains "$(asked)" "restart proxy" "nor the proxy restarted"
    assert_contains "$out" "homespool.example.com: 59 days left of 89 - not due" "and the reason is in the journal"
    assert_contains "$out" "nothing is due" "with the conclusion"
fi

if test_case "the dates are read in the proxy image, without starting what it depends on"; then
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 30 60)"
    assert_contains "$(asked)" "run --rm --no-deps --entrypoint sh proxy" "the proxy image, alone"
    assert_contains "$(verified)" "/etc/nginx/certs/certificates/\$h.crt" "reading where the proxy serves from"
fi

if test_case "a certificate inside its last third is due"; then
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 70 20)"
    assert_contains "$(asked)" "pull --quiet certs" "the image is pulled"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "and the name renewed"
    assert_contains "$out" "- due" "and said to be due"
fi

if test_case "the margin lego's jitter can reach is due, and the day before it is not"; then
    # lego renews at a third of the lifetime, moved by up to five percent of it: for ninety days,
    # anywhere from 25.5 to 34.5 days left. Calling 34 "not due" would skip a day lego would have
    # renewed on; 36 is outside anything it can reach.
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 56 34)"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "34 days of 90 is due"

    test_case "the margin lego's jitter can reach is due, and the day before it is not" > /dev/null
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 54 36)"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "36 days of 90 is not"
fi

if test_case "the window is a share of the lifetime, not a count of days"; then
    # Twenty days left is due on a ninety-day certificate and not on a forty-five-day one.
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 25 20)"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "20 days of 45 is not due"

    test_case "the window is a share of the lifetime, not a count of days" > /dev/null
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 29 16)"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "16 days of 45 is"
fi

if test_case "a short-lived certificate is due from half its lifetime"; then
    # Three days left of six is 50%: outside the long-lived rule, inside lego's rule for ten days
    # or less.
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 3 3)"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "3 days of 6 is due"

    test_case "a short-lived certificate is due from half its lifetime" > /dev/null
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 2 4)"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "4 days of 6 is not"
fi

if test_case "only the names that are due are renewed and verified"; then
    renew "homespool.example.com;other.example.com" "" "" "" \
        "$(issued homespool.example.com 30 60; issued other.example.com 80 10)"
    assert_status "$status" 0 "a clean run"
    assert_contains "$(asked)" "LEGO_DOMAINS=other.example.com" "the due name is renewed"
    assert_not_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "the other is left alone"
    assert_contains "$(verified)" "[ -s /certs/certificates/other.example.com.crt ]" "the due name is verified"
    assert_not_contains "$(verified)" "[ -s /certs/certificates/homespool.example.com.crt ]" "and only that one"
fi

if test_case "a name is not mistaken for another that ends the same way"; then
    # The answer is matched on the whole name: ha.example.com's dates say nothing about
    # a.example.com, which has no certificate yet.
    renew "a.example.com" "" "" "" "$(issued ha.example.com 30 60)"
    assert_contains "$(asked)" "LEGO_DOMAINS=a.example.com" "the name with no certificate is due"
fi

if test_case "a name the proxy has no certificate for is due"; then
    renew "homespool.example.com;new.example.com" "" "" "" "$(issued homespool.example.com 30 60)"
    assert_contains "$(asked)" "LEGO_DOMAINS=new.example.com" "the new name is obtained"
    assert_contains "$out" "new.example.com: no certificate and key the proxy can read - due" "and the reason given"
fi

if test_case "a date that cannot be read is due, not skipped"; then
    renew "homespool.example.com" "" "" "" "homespool.example.com|soon|later"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "doubt goes to lego"

    test_case "a date that cannot be read is due, not skipped" > /dev/null
    renew "homespool.example.com" "" "" "" "homespool.example.com||"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "and so does an empty one"
fi

if test_case "a proxy image that will not run makes every name due"; then
    # The gate may only skip a run it has shown to be unnecessary. With no answer at all, lego is
    # asked as it was before there was a gate, and decides for itself.
    renew "homespool.example.com;other.example.com" "" "" "" "" 1
    assert_status "$status" 0 "not being able to tell is not a failed renewal"
    assert_contains "$out" "treating every name as due" "it is said"
    assert_contains "$out" "no such service: proxy" "with the reason compose gave"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "the first name goes to lego"
    assert_contains "$(asked)" "LEGO_DOMAINS=other.example.com" "and the second"
fi

if test_case "a refused name still fails the unit on a day nothing is due"; then
    renew "no_good.example.com;homespool.example.com" "" "" "" "$(issued homespool.example.com 30 60)"
    assert_status "$status" 1 "the bad entry is still a failure"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "with nothing renewed"
fi

if test_case "the daily questions are asked of the proxy image, and the certs service is not started"; then
    # The certs service is given the DNS provider's token whatever it is started to do, so a day
    # with nothing due must not start it even to read the list of names.
    renew "homespool.example.com" "" "" "" "$(issued homespool.example.com 30 60)"
    assert_contains "$(asked)" "--entrypoint sh proxy -c printf %s \"\${ACME_HOSTS-!}\"" "the names are read through the proxy"
    assert_not_contains "$(asked)" "sh certs" "no shell is started in the certs service"
    assert_not_contains "$(asked)" "run --rm -e" "nor lego itself"
    assert_not_contains "$(asked)" "pull" "and nothing is pulled"
fi

if test_case "a proxy service that was never given ACME_HOSTS fails the unit"; then
    # What the read answers when compose.yaml is older than the script. Not "nothing to renew".
    renew "!"
    assert_status "$status" 1 "a compose file that cannot answer is a failure"
    assert_contains "$out" "does not carry ACME_HOSTS" "and says what is wrong"
    assert_not_contains "$out" "nothing to renew" "and is not reported as nothing to do"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "with nothing asked of any authority"
fi

if ! command -v openssl > /dev/null 2>&1; then
    echo "SKIP  the cases that read real certificates: no openssl here."
else
    if test_case "a real certificate with its key, far from expiry, is not due"; then
        real_certificate homespool.example.com 90
        renew "homespool.example.com"
        assert_status "$status" 0 "a clean run"
        assert_contains "$out" "days left of 90 - not due" "the dates openssl prints are understood"
        assert_not_contains "$(asked)" "LEGO_DOMAINS" "and lego is not started"
    fi

    if test_case "a real certificate whose key is missing is due"; then
        # Served the self-signed certificate whatever its dates say, and the verification runs over
        # the due names alone - so "not due" here would mean nothing ever looks at it again.
        real_certificate homespool.example.com 90
        rm "$cert_dir/homespool.example.com.key"
        renew "homespool.example.com"
        assert_contains "$out" "no certificate and key the proxy can read - due" "the missing key makes it due"
        assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "so lego is asked"
        assert_contains "$(verified)" "[ -s /certs/certificates/homespool.example.com.key ]" "and the key is verified afterwards"
    fi

    if test_case "a real certificate whose key is empty is due"; then
        real_certificate homespool.example.com 90
        : > "$cert_dir/homespool.example.com.key"
        renew "homespool.example.com"
        assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "an empty key is no key"
    fi

    if test_case "a file that is not a certificate is due"; then
        real_certificate homespool.example.com 90
        echo "not a certificate" > "$cert_dir/homespool.example.com.crt"
        renew "homespool.example.com"
        assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "what openssl cannot read goes to lego"
    fi

    if test_case "of two real certificates only the one without a key is renewed"; then
        real_certificate homespool.example.com 90
        real_certificate other.example.com 90
        rm "$cert_dir/other.example.com.key"
        renew "homespool.example.com;other.example.com"
        assert_contains "$(asked)" "LEGO_DOMAINS=other.example.com" "the broken name is renewed"
        assert_not_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "the sound one is left alone"
    fi
fi

if test_case "a registry that cannot be reached warns, and the renewal goes ahead anyway"; then
    renew "homespool.example.com" "" 1
    assert_status "$status" 0 "an unreachable registry is not a failed renewal"
    assert_contains "$out" "could not pull the current lego image" "but it is said"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "and the name is still renewed with the image already here"
fi

if test_case "a hostile name never reaches a shell, and is refused by name"; then
    # The shape that makes the verification payload three commands instead of one: close the test
    # the script opens, run something, and leave a fragment that parses.
    #
    # NO WHITESPACE IN IT, deliberately. The trim above strips every space, so a payload written
    # with them arrives as one word and does not run - which makes a spaced payload the one case
    # this would pass without a guard at all. A command taking no arguments needs no space.
    renew 'x];touch${IFS}INJECTED;['
    assert_contains "$out" "not a usable hostname" "the name is refused"
    assert_not_contains "$(verified)" "INJECTED" "no payload is built from it"
    assert_not_contains "$(verified)" "touch" "nothing shell-shaped reaches sh -c"
    assert_not_contains "$(asked)" "LEGO_DOMAINS=x]" "and no certificate is asked for"
    [ -e "$scratch/compose/INJECTED" ] && fail "the injected command ran" || passed=$((passed + 1))
fi

if test_case "a refused name fails the unit, so the timer reports it"; then
    # An underscore, which is the realistic version of this: legal in a DNS label, outside the
    # hostname character set, and refused by every authority.
    renew "no_good.example.com"
    assert_status "$status" 1 "a name that cannot be used is a failure"
    assert_contains "$out" "refusing no_good.example.com" "and named in the refusal"
fi

if test_case "a leading dot is refused"; then
    # A name that is really a suffix. It would become /certs/certificates/.example.com.crt, which is
    # not what anybody meant by it.
    renew ".example.com"
    assert_contains "$out" "refusing .example.com" "refused"
    assert_not_contains "$(asked)" "LEGO_DOMAINS=.example.com" "and never asked for"
fi

if test_case "one unusable name does not stop a good one beside it renewing"; then
    renew 'homespool.example.com;bad$name;other.example.com'
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "the first good name renews"
    assert_contains "$(asked)" "LEGO_DOMAINS=other.example.com" "and so does the one after the bad entry"
    assert_not_contains "$(asked)" 'LEGO_DOMAINS=bad$name' "the bad entry is skipped"
    assert_status "$status" 1 "and the unit still fails"
fi

if test_case "a glob does not become the names of the files beside the compose file"; then
    # Pathname expansion applies to the unquoted split, so without -f this asks a certificate
    # authority for a certificate for compose.yaml.
    renew "*"
    assert_not_contains "$(asked)" "LEGO_DOMAINS=compose.yaml" "the compose file is not a domain name"
    assert_not_contains "$(asked)" "LEGO_DOMAINS=secret.pem" "nor is anything else in the directory"
    assert_contains "$out" "not a usable hostname" "the glob itself is refused, unexpanded"
fi

if test_case "a backslash in a name is refused, not read as an escape"; then
    # dash's echo reads \0056 as a dot, so a trim through it would ask an authority for evil.com.
    renew 'evil\0056com'
    assert_not_contains "$(asked)" "LEGO_DOMAINS=evil.com" "the escape does not become another name"
    assert_contains "$out" 'refusing evil\0056com' "the name is refused as written"
    assert_status "$status" 1 "and the unit fails"
fi

if test_case "a stray space around a semicolon is trimmed rather than refused"; then
    renew " homespool.example.com ; other.example.com "
    assert_status "$status" 0 "a typo in spacing is not a failure"
    assert_contains "$(asked)" "LEGO_DOMAINS=homespool.example.com" "the first name survives the trim"
    assert_contains "$(asked)" "LEGO_DOMAINS=other.example.com" "and so does the second"
fi

if test_case "an empty ACME_HOSTS is not a fault"; then
    renew ""
    assert_status "$status" 0 "a deployment with no public name is a complete configuration"
    assert_contains "$out" "nothing to renew" "and is told so"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "with nothing asked of any authority"
fi

if test_case "a failed read of ACME_HOSTS fails the unit rather than reading as an empty one"; then
    # The two used to look the same: "" meant no ACME configured, so a daemon error or an
    # unreadable dns.env exited 0 with the certificate left to expire.
    renew "homespool.example.com" "" "" 1
    assert_status "$status" 1 "an unreadable configuration is a failure"
    assert_contains "$out" "could not read ACME_HOSTS" "and says so"
    assert_contains "$out" "permission denied reading /etc/lego/dns.env" "with the reason compose gave"
    assert_not_contains "$out" "nothing to renew" "and is not reported as nothing to do"
    assert_not_contains "$(asked)" "LEGO_DOMAINS" "with nothing asked of any authority"
fi

echo
if [ "$failed" -eq 0 ]; then
    echo "$passed assertions passed."
else
    echo "$failed failed, $passed passed."
    exit 1
fi
