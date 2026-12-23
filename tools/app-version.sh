#!/usr/bin/env bash
#
# Prints the version the application in an image should report, and nothing else:
#
#   0.1.0        # HEAD is the release: it carries the tag v0.1.0 and the working tree matches it
#   0.1.1-dev    # any other build whose newest release is v0.1.0
#                # nothing, when no release can be seen
#
# A local build works this out for itself: MinVer reads the tags during compilation (see
# Directory.Build.props). A container build cannot, because .dockerignore excludes **/.git, so the
# answer is computed out here and passed in. It follows MinVer's rules - the highest v-tag HEAD
# descends from, three numbers or it is not one, and the next patch after it - with one difference:
# MinVer adds how many commits have been made since, 0.1.1-dev.33, by a count git has no command for.
# That is left off rather than given a second meaning; the commit beside it says which build it is.
#
# After a pre-release, 0.2.0-beta.1.dev: later than that beta and earlier than the next.
#
# FAILS on a release whose tag is not three numbers, such as v0.2, before anything is built: MinVer
# does not take v0.2 for a version, so the compile would refuse it a few minutes in.
#
# PRINTS NOTHING when there is no repository, no git or no such tag. No tag usually means a shallow
# clone, which has the commit and not the history the tag is in. The application then calls itself
# 0.0.0-dev, which is MinVer's answer to the same question.
set -uo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version_tag='^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'

release="$("$repo_root/tools/release-version.sh")"
if [ -n "$release" ]; then
    if ! grep -qE "$version_tag" <<< "v$release"; then
        echo "app-version.sh: the release tag v$release is not a version of three numbers, such as v0.2.0" >&2
        exit 1
    fi
    printf '%s\n' "$release"
    exit 0
fi

command -v git >/dev/null 2>&1 || exit 0

# versionsort.suffix puts v0.2.0-beta.1 before v0.2.0; without it git sorts it after.
tags="$(git -C "$repo_root" -c versionsort.suffix=- tag --merged HEAD --list 'v[0-9]*' \
    --sort=-version:refname 2>/dev/null)" || exit 0
tag="$(grep -m 1 -E "$version_tag" <<< "$tags")" || exit 0

version="${tag#v}"
case "$version" in
    *-*) printf '%s.dev\n' "$version" ;;
    *) printf '%s.%s-dev\n' "${version%.*}" "$((${version##*.} + 1))" ;;
esac
