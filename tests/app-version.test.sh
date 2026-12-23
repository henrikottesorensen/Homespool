#!/usr/bin/env bash
#
# Tests for tools/app-version.sh - the version an image's application reports - and for the wiring
# that carries it into the compile.
#
#   tests/app-version.test.sh             # run them all
#   tests/app-version.test.sh wiring      # run only tests whose name contains "wiring"
#
# No test framework, for the reason tests/setup-env.test.sh gives at length.
#
# WHY THIS EXISTS. An image cannot read the git tag it is built from, and one that was not told its
# version builds, starts and says 0.0.0-dev. Nothing else fails. The script runs against scratch
# repositories; the wiring is read, not built, so no daemon is needed.
set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$tests_dir/.." && pwd)"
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

assert_line() {
    if grep -qxF -- "$2" "$repo_root/$1"; then passed=$((passed + 1)); else fail "$3" "no line in $1: $2"; fi
}

test_case() {
    case "$1" in
        *"$filter"*) ;;
        *) return 1 ;;
    esac
    echo "- $1"
    cleanup
    scratch="$(cd "$(mktemp -d "${TMPDIR:-/tmp}/app-version.XXXXXX")" && pwd)"
    return 0
}

in_repo() { git -C "$scratch/repo" -c user.name=test -c user.email=test@example.net "$@"; }

commit() { in_repo commit -q --allow-empty -m "$1"; }

# A scratch repository with the two scripts in it and one commit.
repository() {
    mkdir -p "$scratch/repo/tools"
    cp "$repo_root/tools/app-version.sh" "$repo_root/tools/release-version.sh" "$scratch/repo/tools/"
    in_repo init -q
    in_repo add -A
    commit initial
}

version() {
    output="$("${1:-$scratch/repo}/tools/app-version.sh" 2> "$scratch/stderr")"
    status=$?
}

assert_version() {
    version
    assert_equals "$output" "$1" "$2"
    assert_equals "$status" 0 "$2: exit status"
}

if test_case "a release is its own version, and a changed tree or a later commit is not the release"; then
    repository
    in_repo tag v0.1.0
    assert_version 0.1.0 "on the tag"
    touch "$scratch/repo/new-file"
    assert_version 0.1.1-dev "on the tag, with an uncommitted file"
    rm "$scratch/repo/new-file"
    commit later
    assert_version 0.1.1-dev "a commit after the tag"
fi

if test_case "an annotated tag counts"; then
    repository
    in_repo tag -a -m release v0.1.0
    commit later
    assert_version 0.1.1-dev "after an annotated tag"
fi

if test_case "the highest release wins, by number and not by spelling or distance"; then
    repository
    in_repo tag v0.10.0
    commit second
    in_repo tag v0.9.3
    commit third
    assert_version 0.10.1-dev "0.10.0 over the nearer 0.9.3"
fi

if test_case "a release this commit does not descend from is not counted"; then
    repository
    in_repo tag v0.1.0
    commit later
    in_repo branch other
    commit release
    in_repo tag v0.2.0
    in_repo checkout -q other
    assert_version 0.1.1-dev "on a branch without 0.2.0"
fi

if test_case "a pre-release comes before its release, and a build after it before the next"; then
    repository
    in_repo tag v0.2.0-beta.1
    assert_version 0.2.0-beta.1 "on the pre-release"
    commit later
    assert_version 0.2.0-beta.1.dev "after the pre-release"
    in_repo tag v0.2.0
    commit last
    assert_version 0.2.1-dev "after the release that followed"
fi

if test_case "a tag that is not a version of three numbers is passed over"; then
    repository
    in_repo tag v0.1.0
    commit second
    in_repo tag v9.9
    in_repo tag vnext
    in_repo tag 7.0.0
    commit third
    assert_version 0.1.1-dev "after v9.9, vnext and 7.0.0"
fi

if test_case "a release tagged with two numbers is refused"; then
    repository
    in_repo tag v0.2
    version
    assert_equals "$status" 1 "exit status on v0.2"
    assert_equals "$output" "" "nothing on standard output"
    if grep -qF 'v0.2 is not a version of three numbers' "$scratch/stderr"; then passed=$((passed + 1)); else
        fail "names the tag" "$(cat "$scratch/stderr")"
    fi
fi

if test_case "prints nothing and succeeds with no tag, in a shallow clone, and outside a repository"; then
    repository
    assert_version "" "no tag"
    in_repo tag v0.1.0
    commit later
    git clone -q --depth 1 "file://$scratch/repo" "$scratch/shallow"
    version "$scratch/shallow"
    assert_equals "$output/$status" "/0" "a shallow clone"
    mkdir -p "$scratch/tarball/tools"
    cp "$repo_root/tools/app-version.sh" "$repo_root/tools/release-version.sh" "$scratch/tarball/tools/"
    output="$(GIT_CEILING_DIRECTORIES="$scratch" "$scratch/tarball/tools/app-version.sh" 2>&1)"
    assert_equals "$output/$?" "/0" "a source archive"
fi

if test_case "wiring: both builders compute it, compose passes it on, and the compile reads it"; then
    assert_line build.sh 'HOMESPOOL_APP_VERSION="$("$repo_root/tools/app-version.sh")"' "build.sh computes it"
    assert_line build.sh 'export HOMESPOOL_APP_VERSION' "build.sh exports it"
    assert_line pi/build.sh '    HOMESPOOL_APP_VERSION="$("$repo_root/tools/app-version.sh")"' "pi/build.sh computes it"
    assert_line pi/build.sh '    export HOMESPOOL_APP_VERSION' "pi/build.sh exports it"
    assert_line compose.yaml '        HOMESPOOL_APP_VERSION: "${HOMESPOOL_APP_VERSION:-}"' "compose.yaml passes it"
    # From the ARG to the compile: an ENV after the RUN, or an ARG in another stage, is an empty value.
    stage="$(awk '/ AS build$/ { on = 1; next } /^RUN dotnet build / { exit } on' "$repo_root/Homespool.Host/Dockerfile" |
        grep -E '^(ARG HOMESPOOL_APP_VERSION|ENV MinVerVersionOverride)=')"
    assert_equals "$stage" 'ARG HOMESPOOL_APP_VERSION=
ENV MinVerVersionOverride=$HOMESPOOL_APP_VERSION' "the build stage sets it before compiling"
    # publish-main.yml builds a commit after the release, whose tag only a full checkout has.
    platform="$(awk '/^  platform:$/ { on = 1; next } /^  [a-z]+:$/ { on = 0 } on' "$repo_root/.github/workflows/publish-main.yml")"
    if grep -qxF '          fetch-depth: 0' <<< "$platform"; then passed=$((passed + 1)); else
        fail "publish-main.yml's platform job checks out the whole history"
    fi
fi

echo
echo "passed: $passed  failed: $failed"
[ "$failed" -eq 0 ]
