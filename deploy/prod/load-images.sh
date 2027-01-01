#!/usr/bin/env bash
# Verify and pull the server and SFU images from GHCR using their pinned release tags.
set -euo pipefail
umask 077
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
source "$script_dir/release.sh"
load_release_manifest || release_die 'release.env is missing; run this script from a Rokat release bundle.'
command -v docker >/dev/null || release_die 'Docker is required.'
command -v sha256sum >/dev/null || release_die 'sha256sum is required.'
[[ -f $release_bundle_dir/SHA256SUMS && -f $release_bundle_dir/SOURCES.txt ]] ||
  release_die 'The release checksum or source links file is missing.'
awk '$2 == "release.env" { manifest++ } $2 == "SOURCES.txt" { sources++ }
     END { exit !(manifest == 1 && sources == 1) }' "$release_bundle_dir/SHA256SUMS" ||
  release_die 'SHA256SUMS must include the release manifest and source links.'
(cd -- "$release_bundle_dir" && sha256sum --check --strict --status SHA256SUMS) ||
  release_die 'The release bundle failed its SHA-256 integrity check.'

docker pull "$ROKAT_SERVER_IMAGE" || release_die "Could not pull the pinned server image $ROKAT_SERVER_IMAGE."
docker pull "$ROKAT_SFU_IMAGE" || release_die "Could not pull the pinned SFU image $ROKAT_SFU_IMAGE."
resolve_release_image_ids
verify_release_images
printf 'Pulled and verified Rokat %s images for linux/amd64.\n' "$ROKAT_VERSION"
