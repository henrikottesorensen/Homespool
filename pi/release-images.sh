#!/usr/bin/env bash
#
# The published images a card built from a release carries, instead of images built on the machine
# that made it. pi/build.sh runs it in two steps:
#
#   pi/release-images.sh check <registry> <repository> <version> <commit>
#   pi/release-images.sh pull <container> <registry> <repository> <version> <commit>
#
# check - before the card is built: each of the three images is published under the release's
#   version with a linux/arm64 image whose revision label is the commit checked out, and is attested.
#   Read from the registry, nothing pulled, so a release that was never published, is still private,
#   or was published from another commit fails in seconds rather than after the root filesystem.
# pull - into the card's Docker store, through the build daemon running in <container>: each image
#   pulled for linux/arm64 under the version, its revision checked again, the digest it pulled as
#   checked for its attestation, and tagged latest, the tag the card's compose.yaml asks for when .env
#   pins none.
#
# ATTESTED MEANS GITHUB HOLDS A BUILD PROVENANCE ATTESTATION FOR THE IMAGE'S DIGEST, made by
# <repository>'s publish-images.yml from the release's v-tag on a GitHub-hosted runner, which
# `gh attestation verify` checks against Sigstore's certificate for that workflow. The revision label
# is the image's word about itself and anyone who can push can write it; the attestation is the one
# check that whoever pushed the image is the release workflow. <repository> comes from pi/build.sh,
# never from the image's own source label, for the same reason. pull checks again by digest because
# a tag can move between the two steps, and the digest is what the card's store keeps. A release
# published before the workflow attested has nothing to check and is refused.
#
# PULLED BY THE DAEMON THAT WRITES THE CARD'S STORE, NOT SAVED AND LOADED. A pulled image records
# the registry's digest for it, and that digest is how the update check knows the running image is
# the published one; `docker load` brings the image without it, and the card would then report its
# own release as built from source, with nothing to compare.
#
# Under the version rather than the commit, which is the tag a rebuild of the release would move;
# the revision check is what ties it to the commit. Needs docker with buildx, jq, and gh signed in
# to GitHub - in Actions, GH_TOKEN - since gh reads attestations through GitHub's API.
set -euo pipefail

names=(homespool homespool-proxy homespool-go2rtc)
revision_label="org.opencontainers.image.revision"

die() {
    echo "$0: $*" >&2
    exit 1
}

usage() {
    sed -n '6,7p' "${BASH_SOURCE[0]}" | sed 's/^#  *//' >&2
    exit 2
}

# Fails unless image $1 - by tag or by digest - is attested by repository $2's release workflow,
# from the tag of version $3. gh's own answer is kept for the refusal, since it says which part of
# the check failed.
attested() {
    local reference="$1" repository="$2" version="$3" answer
    answer="$(gh attestation verify "oci://$reference" --repo "$repository" \
        --signer-workflow "$repository/.github/workflows/publish-images.yml" \
        --source-ref "refs/tags/v$version" --deny-self-hosted-runners 2>&1 >/dev/null)" ||
        die "$reference is not attested by $repository's publish-images.yml for v$version: $answer"
}

needs_gh() {
    command -v gh >/dev/null 2>&1 || die "needs gh, to check the images' attestations"
}

check() {
    [ $# -eq 4 ] || usage
    local registry="$1" repository="$2" version="$3" commit="$4" name reference published config revision
    command -v jq >/dev/null 2>&1 || die "needs jq, to read the registry's answer"
    needs_gh

    for name in "${names[@]}"; do
        reference="$registry/$name:$version"
        published="$(docker buildx imagetools inspect --format '{{json .Image}}' "$reference")" ||
            die "could not read $reference - is the release published, and its package public?"

        # A single manifest answers with its one configuration, an index with one per platform.
        config="$(jq -c '
            def arm64: .os == "linux" and .architecture == "arm64";
            if has("config") then (if arm64 then . else null end)
            else [to_entries[] | select(.key | test("^linux/arm64(/v8)?$")) | .value][0]
            end' <<< "$published")" ||
            die "could not read $reference's configuration"
        case "$config" in
            "" | null) die "$reference has no linux/arm64 image" ;;
        esac
        revision="$(jq -r --arg l "$revision_label" '.config.Labels[$l] // ""' <<< "$config")"
        [ "$revision" = "$commit" ] ||
            die "$reference is revision '$revision' in the registry, not $commit"
        attested "$reference" "$repository" "$version"
        echo "    $reference is $commit, for linux/arm64, attested"
    done
}

pull() {
    [ $# -eq 5 ] || usage
    local container="$1" registry="$2" repository="$3" version="$4" commit="$5"
    local name reference revision pulled
    needs_gh

    for name in "${names[@]}"; do
        reference="$registry/$name:$version"
        docker exec "$container" docker pull --quiet --platform linux/arm64 "$reference" \
            >/dev/null || die "could not pull $reference into the card's store"
        revision="$(docker exec "$container" docker image inspect \
            --format "{{index .Config.Labels \"$revision_label\"}}" "$reference")" ||
            die "could not inspect $reference in the card's store"
        [ "$revision" = "$commit" ] ||
            die "$reference pulled as revision '$revision', not $commit"
        # The digest the store recorded for the pull: the index's, which is what was attested.
        pulled="$(docker exec "$container" docker image inspect \
            --format '{{range .RepoDigests}}{{println .}}{{end}}' "$reference" |
            grep -F "$registry/$name@" | head -n 1)" || true
        [ -n "$pulled" ] || die "$reference has no digest from $registry in the card's store"
        attested "$pulled" "$repository" "$version"
        docker exec "$container" docker tag "$reference" "$registry/$name:latest" ||
            die "could not tag $reference as latest in the card's store"
    done
}

[ $# -ge 1 ] || usage
mode="$1"
shift
case "$mode" in
    check) check "$@" ;;
    pull) pull "$@" ;;
    *) usage ;;
esac
