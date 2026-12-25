#!/usr/bin/env bash
#
# Writes an SBOM - the list of every package, with its version - for each image a release published,
# one file per image and architecture:
#
#   tools/image-sboms.sh <digests> <directory> amd64 arm64
#
# <digests> is what tools/publish-images.sh wrote to PUBLISHED_DIGESTS, duplicates removed: a line per
# image, the index's digest as hex, two spaces, the repository. The images are asked for by those
# digests and never by a tag, so what is listed is what was published, whatever has moved since.
#
# The files are CycloneDX JSON, named <image>-<version>-<architecture>.cdx.json. One per architecture
# because each is an image of its own, with its own packages at its own versions.
#
# TRIVY IS HANDED NOTHING BUT A SAVED IMAGE, as in tools/scan-images.sh, and here no network either: a
# list of packages needs no vulnerability database. tools/trivy-image.sh says which Trivy, and why it
# is pinned.
#
# So Trivy knows its subject only as a file in /work, and the SBOM it writes says so. What the SBOM
# describes is filled in afterwards: the repository, the release, the architecture's own digest as a
# package URL, and the digest of the index it came from, which is the one a tag resolves to.
#
# WHAT TRIVY FINDS is the distribution's packages, the .NET runtime, the NuGet packages in the
# application's .deps.json, the Go modules recorded in go2rtc's binary, and a client library by the
# package.json beside its files in wwwroot/lib - which is why Homespool.Host.csproj copies one there.
# It does not find what a package carries inside itself: Bootstrap's bundle holds a Popper nothing
# declares.
#
# ONE FILE IS SKIPPED: the libintl .jar of Debian's gettext-base, in the proxy's base image. Trivy names a
# .jar from a database it downloads, and stops without one. That package is in the list as Debian's
# own, .jar and all, so nothing is lost; any other .jar still stops the run, because it might be a
# package nothing else lists.
#
# FAILS WHEN AN SBOM COULD NOT BE MADE, or lists no packages at all, which is what a scan of something
# Trivy did not recognise looks like. Only for a release, since the files are named by its version.
# Needs docker with buildx, and jq. Pulls anonymously unless Docker is signed in.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

die() {
    echo "$0: $*" >&2
    exit 1
}

if [ $# -lt 3 ]; then
    echo "usage: $0 <digests> <directory> <architecture>..." >&2
    exit 2
fi
digests="$1"
directory="$2"
shift 2
architectures=("$@")

for tool in docker jq; do
    command -v "$tool" >/dev/null 2>&1 || die "$tool is needed and is not on PATH"
done

# An architecture becomes part of a file name, so it is a plain word or nothing.
for arch in "${architectures[@]}"; do
    case "$arch" in
        "" | *[!a-z0-9]*) die "'$arch' is not an architecture, such as amd64 or arm64" ;;
    esac
done

[ -s "$digests" ] || die "$digests names no published images"

version="$("$repo_root/tools/release-version.sh")"
[ -n "$version" ] || die "HEAD is not a release, and an SBOM is named by the release it describes"

trivy_image="$("$repo_root/tools/trivy-image.sh")"
skipped_jar="usr/share/java/libintl-*.jar"
work="$(mktemp -d "${TMPDIR:-/tmp}/image-sboms.XXXXXX")"
trap 'rm -rf "$work"' EXIT
mkdir -p "$directory"

# Writes the SBOM of the one-architecture image $3, for architecture $2, out of the index
# $1@sha256:$4, to $5.
write_sbom() {
    local repository="$1" arch="$2" digest="$3" index="$4" file="$5" pinned="$1@$3"

    docker pull --quiet --platform "linux/$arch" "$pinned" >/dev/null
    docker save "$pinned" -o "$work/image.tar"
    docker run --rm --network none -v "$work:/work" "$trivy_image" image \
        --quiet --no-progress --disable-telemetry --skip-version-check \
        --skip-files "$skipped_jar" \
        --format cyclonedx --input /work/image.tar --output /work/sbom.json
    rm -f "$work/image.tar"
    [ -s "$work/sbom.json" ] || die "Trivy wrote no SBOM for $pinned"

    jq -e '[.components[]? | select(.purl)] | length > 0' "$work/sbom.json" >/dev/null ||
        die "the SBOM for $pinned lists no packages"

    # The package URL as Trivy writes one for an image it pulled itself, its values percent-encoded.
    jq --arg repository "$repository" --arg name "${repository##*/}" --arg version "$version" \
        --arg arch "$arch" --arg digest "$digest" --arg index "sha256:$index" '
        .metadata.component.name = $repository
        | .metadata.component.version = $version
        | .metadata.component.purl =
            "pkg:oci/\($name)@\($digest | @uri)?arch=\($arch)&repository_url=\($repository | @uri)"
        | .metadata.component.properties += [
            {name: "io.github.henrikottesorensen.homespool.index.digest", value: $index}
          ]' "$work/sbom.json" > "$work/named.json"
    # Moved once it is whole, so the directory never holds part of one.
    mv "$work/named.json" "$file"
    rm -f "$work/sbom.json"

    echo "==> $file: $(jq '[.components[] | select(.purl)] | length' "$file") packages in $pinned"
}

# read fails on a last line with no newline after it, having read it all the same: that line counts too.
while read -r index repository rest || [ -n "$index" ]; do
    [[ "$index" =~ ^[0-9a-f]{64}$ ]] && [ -n "${repository##*/}" ] && [ -z "$rest" ] ||
        die "$digests has a line that is not a digest and a repository: $index $repository${rest:+ $rest}"

    docker buildx imagetools inspect --raw "$repository@sha256:$index" > "$work/index.json"

    for arch in "${architectures[@]}"; do
        digest="$(jq -r --arg arch "$arch" '
            [.manifests[]? | select(.platform.os == "linux" and .platform.architecture == $arch).digest]
            | if length == 1 then .[0] else "" end' "$work/index.json")"
        [ -n "$digest" ] || die "$repository@sha256:$index holds no one linux/$arch image"

        file="$directory/${repository##*/}-$version-$arch.cdx.json"
        [ ! -e "$file" ] || die "$file is already there: $digests names ${repository##*/} twice, or the directory is not empty"

        # Not the loop's stdin: docker would otherwise be free to read the rest of the list.
        write_sbom "$repository" "$arch" "$digest" "$index" "$file" < /dev/null
    done
done < "$digests"
