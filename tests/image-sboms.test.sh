#!/usr/bin/env bash
#
# Tests for tools/image-sboms.sh - that it lists what was published, by digest and per architecture,
# that each file says which image it describes, and what it refuses.
#
#   tests/image-sboms.test.sh               # run them all
#   tests/image-sboms.test.sh refuses       # run only tests whose name contains "refuses"
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# Each case builds a scratch git repository holding real copies of the script and the ones it asks for
# the release and the Trivy image, so a v-tag and a commit without one are real git states. docker is
# a stub: it answers the index of each repository from a fixture, and plays Trivy by writing the SBOM
# the real one writes for a saved image, naming /work/image.tar as its subject. jq is the real one,
# because naming the image is jq. Nothing reaches a daemon, a registry or the network.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
filter="${1:-}"

if ! command -v jq >/dev/null 2>&1; then
    echo "SKIP  tests/image-sboms.test.sh: needs jq, which the script under test needs too."
    exit 0
fi

passed=0
failed=0
scratch=""
registry="registry.example.net/owner"
app_index="$(printf 'a%.0s' {1..64})"
proxy_index="$(printf 'b%.0s' {1..64})"

cleanup() { [ -n "$scratch" ] && rm -rf "$scratch"; }
trap cleanup EXIT

fail() {
    failed=$((failed + 1))
    echo "  FAIL  $1"
    shift
    for line in "$@"; do echo "        $line"; done
}

assert_equals() {
    if [ "$1" = "$2" ]; then
        passed=$((passed + 1))
    else
        fail "$3" "expected: $2" "actual: $1"
    fi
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
        fail "$3" "expected exit $2, got $1" "output: $output"
    fi
}

test_case() {
    case "$1" in
        *"$filter"*) ;;
        *) return 1 ;;
    esac
    echo "- $1"
    cleanup
    scratch="$(cd "$(mktemp -d "${TMPDIR:-/tmp}/image-sboms-test.XXXXXX")" && pwd)"
    mkdir -p "$scratch/bin" "$scratch/repo/tools"

    cp "$repo_root/tools/image-sboms.sh" "$repo_root/tools/release-version.sh" \
        "$repo_root/tools/trivy-image.sh" "$scratch/repo/tools/"
    git -C "$scratch/repo" init --quiet
    git -C "$scratch/repo" add .
    git -C "$scratch/repo" -c core.hooksPath=/dev/null -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false \
        commit --quiet --message "a release"
    git -C "$scratch/repo" -c tag.gpgsign=false tag v0.1

    cat > "$scratch/bin/docker" <<'STUB'
#!/bin/sh
printf '%s\n' "$*" >> "$STUB_LOG"
case "$1" in
    buildx)
        # buildx imagetools inspect --raw <reference>. The unknown platform is a build attestation, as
        # buildx puts beside an image unless told not to.
        case "$5" in *homespool-proxy@*) name=proxy ;; *) name=app ;; esac
        printf '{"manifests":[{"digest":"sha256:%s-amd64","platform":{"os":"linux","architecture":"amd64"}}' "$name"
        [ -n "${STUB_NO_ARM64:-}" ] ||
            printf ',{"digest":"sha256:%s-arm64","platform":{"os":"linux","architecture":"arm64"}}' "$name"
        printf ',{"digest":"sha256:%s-attestation","platform":{"os":"unknown","architecture":"unknown"}}]}\n' "$name"
        ;;
    pull)
        # Reads its input, as nothing says docker never will: the list of images must survive it.
        cat > /dev/null
        ;;
    save)
        # save <reference> -o <path>
        printf '%s' "$2" > "$4"
        ;;
    run)
        [ -z "${STUB_TRIVY_FAILS:-}" ] || exit 1
        work=""; previous=""
        for a in "$@"; do
            [ "$previous" != -v ] || work="${a%:/work}"
            previous="$a"
        done
        # The package is named after the saved image, so a test can tell which one was read.
        saved="$(cat "$work/image.tar")"
        [ -z "${STUB_NO_PACKAGES:-}" ] && purl="pkg:deb/ubuntu/${saved##*:}@1.0" || purl=""
        printf '{"bomFormat":"CycloneDX","metadata":{"component":{"bom-ref":"root","type":"container","name":"/work/image.tar","properties":[{"name":"aquasecurity:trivy:SchemaVersion","value":"2"}]}},"components":[{"type":"operating-system","name":"ubuntu"}%s],"dependencies":[{"ref":"root","dependsOn":[]}]}\n' \
            "${purl:+,{\"type\":\"library\",\"purl\":\"$purl\"\}}" > "$work/sbom.json"
        ;;
esac
exit 0
STUB
    chmod 755 "$scratch/bin/docker"

    printf '%s  %s\n%s  %s\n' "$app_index" "$registry/homespool" "$proxy_index" "$registry/homespool-proxy" \
        > "$scratch/digests.txt"

    case "$PATH" in "$scratch/bin:"*) ;; *) PATH="$scratch/bin:$original_path" ;; esac
    export PATH STUB_LOG="$scratch/log"
    unset STUB_NO_ARM64 STUB_TRIVY_FAILS STUB_NO_PACKAGES
    : > "$STUB_LOG"
    return 0
}
original_path="$PATH"

sboms() {
    output="$("$scratch/repo/tools/image-sboms.sh" "$scratch/digests.txt" "$scratch/out" "$@" 2>&1)"
    status=$?
    log="$(cat "$STUB_LOG")"
}

files() { (cd "$scratch/out" 2>/dev/null && ls) | tr '\n' ' '; }
field() { jq -r "$2" "$scratch/out/$1"; }

if test_case "a file for each image and architecture, from the digests published"; then
    sboms amd64 arm64
    assert_status "$status" 0 "the SBOMs are written"
    assert_equals "$(files)" \
        "homespool-0.1-amd64.cdx.json homespool-0.1-arm64.cdx.json homespool-proxy-0.1-amd64.cdx.json homespool-proxy-0.1-arm64.cdx.json " \
        "one each, named by the image, the release and the architecture"
    assert_contains "$log" "inspect --raw $registry/homespool@sha256:$app_index" "the index is read by digest"
    assert_contains "$log" "pull --quiet --platform linux/arm64 $registry/homespool@sha256:app-arm64" \
        "and the architecture's image is pulled by its own"
    assert_equals "$(field homespool-0.1-arm64.cdx.json '.components[].purl // empty')" \
        "pkg:deb/ubuntu/app-arm64@1.0" "each file lists the packages of its own image"
    assert_equals "$(field homespool-proxy-0.1-amd64.cdx.json '.components[].purl // empty')" \
        "pkg:deb/ubuntu/proxy-amd64@1.0" "and not another's"
fi

if test_case "a list whose last line has no newline after it is read to the end"; then
    printf '%s  %s\n%s  %s' "$app_index" "$registry/homespool" "$proxy_index" "$registry/homespool-proxy" \
        > "$scratch/digests.txt"
    sboms amd64
    assert_status "$status" 0 "the SBOMs are written"
    assert_equals "$(files)" "homespool-0.1-amd64.cdx.json homespool-proxy-0.1-amd64.cdx.json " \
        "the last image's too"
fi

if test_case "each file says which image it describes"; then
    sboms amd64 arm64
    file=homespool-proxy-0.1-arm64.cdx.json
    assert_equals "$(field $file .metadata.component.name)" "$registry/homespool-proxy" "the repository"
    assert_equals "$(field $file .metadata.component.version)" "0.1" "the release"
    assert_equals "$(field $file .metadata.component.purl)" \
        "pkg:oci/homespool-proxy@sha256%3Aproxy-arm64?arch=arm64&repository_url=registry.example.net%2Fowner%2Fhomespool-proxy" \
        "the architecture's digest, as a package URL"
    assert_equals \
        "$(field $file '.metadata.component.properties[] | select(.name | endswith("index.digest")).value')" \
        "sha256:$proxy_index" "the index a tag resolves to"
    assert_equals "$(field $file '.metadata.component."bom-ref" == .dependencies[0].ref')" "true" \
        "and the packages still hang from it"
fi

if test_case "Trivy is the pinned one, with a saved image and no network"; then
    sboms amd64
    assert_contains "$log" "run --rm --network none" "no network"
    assert_contains "$log" "$("$repo_root/tools/trivy-image.sh") image" "the pinned image"
    assert_contains "$log" "--skip-files usr/share/java/libintl-*.jar " "only gettext's .jar is skipped"
    assert_contains "$log" "--input /work/image.tar" "a file, not a reference to pull"
    assert_contains "$("$repo_root/tools/trivy-image.sh")" "@sha256:" "and the pin is a digest"
fi

if test_case "refuses an architecture the index does not hold"; then
    export STUB_NO_ARM64=1
    sboms amd64 arm64
    assert_status "$status" 1 "a missing architecture is refused"
    assert_contains "$output" "holds no one linux/arm64 image" "and says which"
fi

if test_case "refuses an SBOM that lists no packages"; then
    export STUB_NO_PACKAGES=1
    sboms amd64
    assert_status "$status" 1 "an empty list is refused"
    assert_contains "$output" "lists no packages" "and says why"
    assert_equals "$(files)" "" "and nothing is written"
fi

if test_case "fails when Trivy does"; then
    export STUB_TRIVY_FAILS=1
    sboms amd64
    assert_status "$status" 1 "a failed scan fails the run"
    assert_equals "$(files)" "" "and nothing is written"
fi

if test_case "refuses a commit that is not a release, before pulling anything"; then
    git -C "$scratch/repo" tag --delete v0.1 >/dev/null
    sboms amd64
    assert_status "$status" 1 "no release is refused"
    assert_contains "$output" "HEAD is not a release" "and says why"
    assert_not_contains "$log" "pull" "nothing is pulled"
fi

if test_case "refuses an empty list, a line that is no digest, and one image twice"; then
    : > "$scratch/digests.txt"
    sboms amd64
    assert_status "$status" 1 "an empty list is refused"
    assert_contains "$output" "names no published images" "and says why"

    printf 'latest  %s\n' "$registry/homespool" > "$scratch/digests.txt"
    sboms amd64
    assert_status "$status" 1 "a tag is no digest"
    assert_contains "$output" "not a digest and a repository" "and says why"

    printf '%s  %s extra\n' "$app_index" "$registry/homespool" > "$scratch/digests.txt"
    sboms amd64
    assert_status "$status" 1 "a third word is refused"
    assert_contains "$output" "not a digest and a repository" "and says why"

    printf '%s  %s/\n' "$app_index" "$registry" > "$scratch/digests.txt"
    sboms amd64
    assert_status "$status" 1 "a repository with no name is refused"
    assert_contains "$output" "not a digest and a repository" "and says why"

    printf '%s  %s\n%s  %s\n' "$app_index" "$registry/homespool" "$proxy_index" "$registry/homespool" \
        > "$scratch/digests.txt"
    sboms amd64
    assert_status "$status" 1 "two digests for one image would write one file twice"
    assert_contains "$output" "is already there" "and says why"
fi

# Trivy names a client library by the package.json beside its files. One copied without it is served
# and in no SBOM, and nothing else would notice.
if test_case "every client library the site serves brings its package.json"; then
    lists="$(tr '\n' ' ' < "$repo_root/Homespool.Host/Homespool.Host.csproj" |
        grep -o '<ClientLibraryFile [^>]*>')"
    assert_contains "$lists" 'Library="bootstrap"' "the lists are found"
    while read -r list; do
        # The files as MSBuild splits them, wherever in the list the name stands.
        served="${list#*Include=\"}"
        served="${served%%\"*}"
        assert_contains ";${served// /};" ";package.json;" \
            "$(grep -o 'Library="[^"]*"' <<< "$list") names its package.json"
    done <<< "$lists"
fi

echo
echo "passed: $passed  failed: $failed"
[ "$failed" -eq 0 ]
