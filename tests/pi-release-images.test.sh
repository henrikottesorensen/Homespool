#!/usr/bin/env bash
#
# Tests for pi/release-images.sh - what a card built from a release accepts as that release's
# published images, the .env.example it ships, and how the images reach the card's store - and that
# pi/build.sh runs it where it has to.
#
#   tests/pi-release-images.test.sh            # run them all
#   tests/pi-release-images.test.sh refuses    # run only tests whose name contains "refuses"
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# docker is a stub: it records every call, answers `buildx imagetools inspect` with a configuration
# per image from the scratch directory, and answers the build daemon's `image inspect` with a
# revision, or the digest it pulled, from the environment. gh is a stub too: it records every call
# and refuses an attestation for any reference named in STUB_UNATTESTED. jq is real, because reading
# the registry's answer is jq. Nothing reaches a daemon, a registry or GitHub.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
script="$repo_root/pi/release-images.sh"
filter="${1:-}"

passed=0
failed=0
scratch=""

registry="ghcr.example.net/someone"
repository="someone/Homespool"
digest="sha256:0000000000000000000000000000000000000000000000000000000000c0ffee"
commit="0123456789abcdef0123456789abcdef01234567"
other="fedcba9876543210fedcba9876543210fedcba98"
names="homespool homespool-proxy homespool-go2rtc"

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

assert_equals() {
    if [ "$1" = "$2" ]; then
        passed=$((passed + 1))
    else
        fail "$3" "expected: $2" "actual: $1"
    fi
}

# Passes when the first line of $3 matching $1 comes before the first matching $2.
assert_before() {
    local first second
    first="$(grep -n -F -- "$1" "$3" | head -n 1 | cut -d: -f1)"
    second="$(grep -n -F -- "$2" "$3" | head -n 1 | cut -d: -f1)"
    if [ -n "$first" ] && [ -n "$second" ] && [ "$first" -lt "$second" ]; then
        passed=$((passed + 1))
    else
        fail "$4" "expected '$1' (line ${first:-none}) before '$2' (line ${second:-none})"
    fi
}

# An image configuration as the registry describes one platform's image.
image_config() {
    printf '{"architecture":"%s","os":"linux","config":{"Labels":{"org.opencontainers.image.revision":"%s"}}}' \
        "$1" "$2"
}

# What `imagetools inspect --format '{{json .Image}}'` answers for an index: one per platform.
publish_index() {
    printf '{"linux/amd64":%s,"linux/arm64":%s}\n' "$(image_config amd64 "$2")" \
        "$(image_config arm64 "$2")" > "$scratch/published/$1"
}

test_case() {
    case "$1" in
        *"$filter"*) ;;
        *) return 1 ;;
    esac
    echo "- $1"
    cleanup
    scratch="$(cd "$(mktemp -d "${TMPDIR:-/tmp}/pi-release-images.XXXXXX")" && pwd)"
    mkdir -p "$scratch/bin" "$scratch/published"

    cat > "$scratch/bin/docker" <<'STUB'
#!/bin/sh
printf '%s\n' "$*" >> "$STUB_LOG"
case "$1" in
    buildx)
        # buildx imagetools inspect --format <format> <reference>
        reference="$6"
        name="${reference##*/}"
        name="${name%%:*}"
        [ -f "$STUB_PUBLISHED/$name" ] || { echo "$reference: not found" >&2; exit 1; }
        cat "$STUB_PUBLISHED/$name"
        ;;
    exec)
        # exec <container> docker <command> ...
        shift 3
        case "$1" in
            pull) [ -n "${STUB_PULL_FAILS:-}" ] && exit 1 ;;
            # image inspect --format <format> <reference>
            image)
                case "$4" in
                    *RepoDigests*)
                        [ -n "${STUB_NO_DIGEST:-}" ] && exit 0
                        name="${5##*/}"
                        printf 'elsewhere.example.net/%s@sha256:bad\n%s@%s\n' "${name%:*}" "${5%:*}" "$STUB_DIGEST"
                        ;;
                    *) printf '%s\n' "$STUB_PULLED_REVISION" ;;
                esac
                ;;
        esac
        ;;
esac
exit 0
STUB
    chmod 755 "$scratch/bin/docker"

    cat > "$scratch/bin/gh" <<'STUB'
#!/bin/sh
printf 'gh %s\n' "$*" >> "$STUB_LOG"
# attestation verify oci://<reference> ...
reference="${3#oci://}"
for unattested in ${STUB_UNATTESTED:-}; do
    if [ "$reference" = "$unattested" ]; then
        echo "Error: failed to fetch attestations for subject" >&2
        exit 1
    fi
done
echo "Verification succeeded!"
STUB
    chmod 755 "$scratch/bin/gh"

    export PATH="$scratch/bin:$PATH"
    export STUB_LOG="$scratch/docker.log"
    export STUB_PUBLISHED="$scratch/published"
    export STUB_PULLED_REVISION="$commit"
    export STUB_DIGEST="$digest"
    unset STUB_PULL_FAILS STUB_UNATTESTED STUB_NO_DIGEST
    : > "$STUB_LOG"
    for name in $names; do
        publish_index "$name" "$commit"
    done
    return 0
}

run() {
    output="$("$script" "$@" 2>&1)"
    status=$?
    log="$(cat "$STUB_LOG")"
}

# ---- check ----------------------------------------------------------------------------------------

if test_case "check: a release whose three images carry the commit for arm64 passes"; then
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 0 "the release is accepted"
    for name in $names; do
        assert_contains "$log" "buildx imagetools inspect --format {{json .Image}} $registry/$name:0.1" \
            "$name is read under the version's tag"
        assert_contains "$output" "$registry/$name:0.1 is $commit, for linux/arm64, attested" \
            "and said to be the commit, and attested"
        assert_contains "$log" "gh attestation verify oci://$registry/$name:0.1 --repo $repository --signer-workflow $repository/.github/workflows/publish-images.yml --source-ref refs/tags/v0.1 --deny-self-hosted-runners" \
            "its attestation is checked: the repository, its release workflow, the release's tag, a GitHub runner"
    done
    assert_not_contains "$log" "pull" "nothing is pulled"
fi

if test_case "check: a single arm64 manifest passes too"; then
    image_config arm64 "$commit" > "$scratch/published/homespool-proxy"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 0 "a single manifest for arm64 is accepted"
fi

if test_case "check: refuses an image published from another commit"; then
    publish_index homespool-go2rtc "$other"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "another commit is refused"
    assert_contains "$output" "$registry/homespool-go2rtc:0.1 is revision '$other' in the registry, not $commit" \
        "and names the image and what it found"
fi

if test_case "check: refuses when only another architecture's image carries the commit"; then
    printf '{"linux/amd64":%s,"linux/arm64":%s}\n' "$(image_config amd64 "$commit")" \
        "$(image_config arm64 "$other")" > "$scratch/published/homespool"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "the arm64 image is the one compared"
    assert_contains "$output" "revision '$other'" "and its revision is the one reported"
fi

if test_case "check: refuses an image without a label"; then
    printf '{"linux/arm64":{"architecture":"arm64","os":"linux","config":{}}}\n' \
        > "$scratch/published/homespool"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "no revision is not the commit"
    assert_contains "$output" "is revision '' in the registry" "and says it found none"
fi

if test_case "check: refuses a release with no arm64 image"; then
    printf '{"linux/amd64":%s}\n' "$(image_config amd64 "$commit")" > "$scratch/published/homespool-proxy"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "an index without arm64 is refused"
    assert_contains "$output" "$registry/homespool-proxy:0.1 has no linux/arm64 image" "and says why"
fi

if test_case "check: refuses a single manifest for another architecture"; then
    image_config amd64 "$commit" > "$scratch/published/homespool"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "an amd64 manifest is refused"
    assert_contains "$output" "has no linux/arm64 image" "and says why"
fi

if test_case "check: refuses an image the registry does not serve"; then
    rm "$scratch/published/homespool-go2rtc"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "an unreadable image is refused"
    assert_contains "$output" "could not read $registry/homespool-go2rtc:0.1" "and names it"
    assert_not_contains "$output" "is revision" "rather than going on to compare nothing"
fi

if test_case "check: refuses an image that is not attested, after reading its revision"; then
    export STUB_UNATTESTED="$registry/homespool-proxy:0.1"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "an unattested image is refused"
    assert_contains "$output" "$registry/homespool-proxy:0.1 is not attested by $repository's publish-images.yml for v0.1: Error: failed to fetch attestations" \
        "and names the image, what it wanted, and gh's answer"
    assert_not_contains "$output" "homespool-proxy:0.1 is $commit" "and does not call it the release"
fi

if test_case "check: refuses another commit before asking for an attestation"; then
    publish_index homespool "$other"
    run check "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "another commit is refused"
    assert_not_contains "$log" "gh attestation verify oci://$registry/homespool:" "nothing is asked of GitHub for it"
fi

if test_case "check: refuses without gh, before reading the registry"; then
    # A PATH of only what the script needs before it looks for gh, since a runner keeps gh in /usr/bin.
    mkdir "$scratch/nogh"
    for tool in bash jq; do ln -s "$(command -v "$tool")" "$scratch/nogh/$tool"; done
    ln -s "$scratch/bin/docker" "$scratch/nogh/docker"
    output="$(PATH="$scratch/nogh" "$script" check "$registry" "$repository" 0.1 "$commit" 2>&1)"
    status=$?
    log="$(cat "$STUB_LOG")"
    assert_status "$status" 1 "no gh is refused"
    assert_contains "$output" "needs gh, to check the images' attestations" "and says why"
    assert_not_contains "$log" "imagetools" "before anything is asked of the registry"
fi

# ---- .env.example ---------------------------------------------------------------------------------

# A card ships the repository's .env.example as it is, so its REGISTRY is what every card's first
# boot follows. Held to pi/build.sh's card_registry here, because nothing at build time checks it.
if test_case ".env.example: names the registry every card's images are named for, and pins no tag"; then
    card_registry="$(sed -n 's/^card_registry="\(.*\)"$/\1/p' "$repo_root/pi/build.sh")"
    assert_equals "$(grep -c '^REGISTRY=' "$repo_root/.env.example")" 1 "one REGISTRY line"
    assert_equals "$(grep '^REGISTRY=' "$repo_root/.env.example")" "REGISTRY=$card_registry" \
        "naming pi/build.sh's card_registry"
    assert_equals "$(grep -c '^HOMESPOOL_TAG=' "$repo_root/.env.example")" 0 "and no tag is pinned, so latest is followed"
fi

# ---- pull -----------------------------------------------------------------------------------------

if test_case "pull: each image is pulled for arm64 through the build daemon, then tagged latest"; then
    run pull homespool-dind "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 0 "the pull succeeds"
    for name in $names; do
        assert_before "exec homespool-dind docker pull --quiet --platform linux/arm64 $registry/$name:0.1" \
            "exec homespool-dind docker tag $registry/$name:0.1 $registry/$name:latest" "$STUB_LOG" \
            "$name is pulled under the version, then tagged latest"
    done
    assert_not_contains "$log" "load" "nothing is loaded from a tarball"
    assert_not_contains "$log" "save" "or saved to one"
fi

if test_case "pull: the digest the store pulled is the one checked, before it is tagged latest"; then
    run pull homespool-dind "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 0 "the pull succeeds"
    for name in $names; do
        assert_before "gh attestation verify oci://$registry/$name@$digest --repo $repository --signer-workflow $repository/.github/workflows/publish-images.yml --source-ref refs/tags/v0.1 --deny-self-hosted-runners" \
            "exec homespool-dind docker tag $registry/$name:0.1 $registry/$name:latest" "$STUB_LOG" \
            "$name's pulled digest from this registry is checked, then tagged latest"
    done
    assert_not_contains "$log" "elsewhere.example.net" "a digest from another registry is not the one checked"
fi

if test_case "pull: refuses a pulled digest that is not attested, before tagging it"; then
    export STUB_UNATTESTED="$registry/homespool-go2rtc@$digest"
    run pull homespool-dind "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "an unattested digest is refused"
    assert_contains "$output" "$registry/homespool-go2rtc@$digest is not attested by $repository's publish-images.yml for v0.1" \
        "and names the digest"
    assert_not_contains "$log" "docker tag $registry/homespool-go2rtc:0.1" "it is not tagged latest"
fi

if test_case "pull: refuses an image the store recorded no digest for"; then
    export STUB_NO_DIGEST=1
    run pull homespool-dind "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "no digest is refused"
    assert_contains "$output" "$registry/homespool:0.1 has no digest from $registry in the card's store" "and says so"
    assert_not_contains "$log" "docker tag" "nothing is tagged latest"
    assert_not_contains "$log" "gh attestation" "and nothing is checked in its place"
fi

if test_case "pull: refuses an image that pulled as another revision, before tagging it"; then
    export STUB_PULLED_REVISION="$other"
    run pull homespool-dind "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "another revision is refused"
    assert_contains "$output" "$registry/homespool:0.1 pulled as revision '$other', not $commit" "and says so"
    assert_not_contains "$log" "docker tag" "nothing is tagged latest"
fi

if test_case "pull: a failed pull fails it"; then
    export STUB_PULL_FAILS=1
    run pull homespool-dind "$registry" "$repository" 0.1 "$commit"
    assert_status "$status" 1 "the failure stops it"
    assert_contains "$output" "could not pull $registry/homespool:0.1 into the card's store" "and names the image"
    assert_not_contains "$log" "docker tag" "nothing is tagged latest"
fi

if test_case "refuses an unknown mode or the wrong arguments"; then
    run frobnicate
    assert_status "$status" 2 "an unknown mode is a usage error"
    run check "$registry" "$repository" 0.1
    assert_status "$status" 2 "a missing argument is a usage error"
    run check "$registry" 0.1 "$commit"
    assert_status "$status" 2 "as is the old form, without the repository"
    run pull homespool-dind "$registry" 0.1 "$commit"
    assert_status "$status" 2 "for pull too"
    assert_not_contains "$log" "imagetools" "and nothing is asked of the registry"
fi

# ---- pi/build.sh ----------------------------------------------------------------------------------

if test_case "wiring: pi/build.sh checks, ships and pulls a release, builds anything else, and names all for GHCR"; then
    build="$repo_root/pi/build.sh"
    assert_contains "$(cat "$build")" 'card_registry="ghcr.io/henrikottesorensen"' \
        "a card's registry is GHCR's"
    assert_contains "$(cat "$build")" 'HOMESPOOL_VERSION="$("$repo_root/tools/release-version.sh")"' \
        "a release is what tools/release-version.sh says"
    assert_contains "$(cat "$build")" 'card_repository="henrikottesorensen/Homespool"' \
        "the attestations are wanted from the repository that publishes them"
    assert_equals "$(sed -n 's/^card_registry="ghcr.io\/\(.*\)"$/\1/p' "$build")" \
        "$(sed -n 's/^card_repository="\([^/]*\)\/.*"$/\1/p' "$build" | tr '[:upper:]' '[:lower:]')" \
        "and it is the owner the registry is named for"
    assert_before '"$pi_dir/release-images.sh" check "$card_registry" "$card_repository" "$HOMESPOOL_VERSION" \' \
        'run_imagegen -f' "$build" "the published images are checked before the root filesystem is built"
    # Step 1's branch: from its if to its fi, the check before the else, the build after it.
    awk '/^if \[ -n "\$HOMESPOOL_VERSION" \]; then$/ { on = 1 } on { print } on && /^fi$/ { exit }' \
        "$build" > "$scratch/step1"
    assert_before 'release-images.sh" check' 'else' "$scratch/step1" "a release is checked, not built"
    assert_before 'else' 'compose.yaml" build --pull' "$scratch/step1" "and anything else is built"
    assert_before 'export REGISTRY="$card_registry"' 'compose.yaml" build --pull' "$scratch/step1" \
        "under GHCR's names, whatever .env says"
    # Unconditional: a line of its own, not indented under either branch.
    assert_equals "$(grep -c '^cp "$repo_root/.env.example" "$payload_dir/"$' "$build")" 1 \
        "every card ships the repository's .env.example as it is"
    assert_contains "$(cat "$build")" 'docker save "$card_registry/homespool:latest" "$card_registry/homespool-proxy:latest"' \
        "and a card built here saves the images under those names"
    assert_not_contains "$(cat "$build")" '.env" 2>/dev/null' "the build's .env is not read for a card's names"
    assert_contains "$(cat "$build")" '        "$card_registry" "$card_repository" "$HOMESPOOL_VERSION" "$release_commit"' \
        "the pull is told the repository too"
    assert_before 'docker run -d --name homespool-dind' '"$pi_dir/release-images.sh" pull homespool-dind' \
        "$build" "the images are pulled by the card's build daemon"
    assert_before '"$pi_dir/release-images.sh" pull homespool-dind' 'docker stop homespool-dind' \
        "$build" "before it stops"
fi

echo
echo "passed: $passed  failed: $failed"
[ "$failed" -eq 0 ]
