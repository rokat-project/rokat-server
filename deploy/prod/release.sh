#!/usr/bin/env bash
# Read image and revision metadata from a portable release bundle.
release_bundle_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
release_file="$release_bundle_dir/release.env"

release_die() { printf '%s\n' "$*" >&2; exit 1; }

load_release_manifest() {
  local line key value
  local -A seen=()
  [[ -f $release_file ]] || return 1
  while IFS= read -r line || [[ -n $line ]]; do
    [[ $line =~ ^([A-Z0-9_]+)=([A-Za-z0-9._/:@+-]*)$ ]] || release_die 'Invalid release.env entry.'
    key=${BASH_REMATCH[1]}
    value=${BASH_REMATCH[2]}
    case "$key" in
      RELEASE_FORMAT|ROKAT_VERSION|ROKAT_PLATFORM|ROKAT_DATABASE_SCHEMA_VERSION|ROKAT_MAINTENANCE_GATE_VERSION|ROKAT_SERVER_IMAGE|ROKAT_SERVER_IMAGE_ID|ROKAT_SERVER_REVISION|ROKAT_SFU_IMAGE|ROKAT_SFU_IMAGE_ID|ROKAT_SFU_REVISION|ROKAT_DEPLOY_REVISION|ROKAT_CONTRACTS_REVISION) ;;
      *) release_die 'Unknown release.env key.' ;;
    esac
    [[ -z ${seen[$key]+x} ]] || release_die 'Duplicate release.env key.'
    seen[$key]=$value
  done < "$release_file"

  [[ ${seen[RELEASE_FORMAT]:-} == 3 && ${seen[ROKAT_PLATFORM]:-} == linux/amd64 ]] ||
    release_die 'Unsupported or invalid release format.'
  [[ ${seen[ROKAT_DATABASE_SCHEMA_VERSION]:-} =~ ^[1-9][0-9]{0,8}$ ]] || release_die 'Invalid database schema compatibility version.'
  [[ ${seen[ROKAT_MAINTENANCE_GATE_VERSION]:-} == 1 ]] || release_die 'Unsupported maintenance gate version.'
  [[ ${seen[ROKAT_VERSION]:-} =~ ^[0-9A-Za-z][0-9A-Za-z.+-]*$ ]] || release_die 'Invalid release version.'
  [[ ${seen[ROKAT_SERVER_IMAGE]:-} =~ ^[A-Za-z0-9][A-Za-z0-9._/:@-]*$ &&
     ${seen[ROKAT_SFU_IMAGE]:-} =~ ^[A-Za-z0-9][A-Za-z0-9._/:@-]*$ ]] || release_die 'Invalid release image reference.'
  [[ ${seen[ROKAT_SERVER_IMAGE_ID]:-} =~ ^sha256:[0-9a-f]{64}$ &&
     ${seen[ROKAT_SFU_IMAGE_ID]:-} =~ ^sha256:[0-9a-f]{64}$ ]] || release_die 'Invalid release image ID.'
  for key in ROKAT_SERVER_REVISION ROKAT_SFU_REVISION ROKAT_DEPLOY_REVISION ROKAT_CONTRACTS_REVISION; do
    [[ ${seen[$key]:-} =~ ^[0-9a-f]{40}$ ]] || release_die "Invalid release revision for $key."
  done
  for key in "${!seen[@]}"; do
    printf -v "$key" '%s' "${seen[$key]}"
  done
}

# A builder can record an OCI index digest while the local Docker engine
# identifies containers by the platform image's config digest. Resolve only
# an exact repository pin. A tag alone must never establish the expected ID.
resolve_release_image_id() {
  local repository=${1%@*} pin=$2 reference metadata id platform digests
  if [[ ${repository##*/} == *:* ]]; then repository=${repository%:*}; fi
  reference="$repository@$pin"
  if metadata=$(docker image inspect --format '{{.Id}} {{.Os}}/{{.Architecture}}{{range .RepoDigests}} {{.}}{{end}}' "$reference" 2>/dev/null); then
    read -r id platform digests <<< "$metadata"
    if [[ $id =~ ^sha256:[0-9a-f]{64}$ && $platform == linux/amd64 && " $digests " == *" $reference "* ]]; then
      printf '%s\n' "$id"
      return
    fi
  fi
  # Locally built images can be pinned directly by config ID.
  printf '%s\n' "$pin"
}

resolve_release_image_ids() {
  ROKAT_SERVER_IMAGE_ID=$(resolve_release_image_id "$ROKAT_SERVER_IMAGE" "$ROKAT_SERVER_IMAGE_ID")
  ROKAT_SFU_IMAGE_ID=$(resolve_release_image_id "$ROKAT_SFU_IMAGE" "$ROKAT_SFU_IMAGE_ID")
}

verify_release_images() {
  verify_release_image "$ROKAT_SERVER_IMAGE" "$ROKAT_SERVER_IMAGE_ID"
  verify_release_image "$ROKAT_SFU_IMAGE" "$ROKAT_SFU_IMAGE_ID"
}

verify_release_image() {
  local image=$1 expected_id=$2 actual
  actual=$(docker image inspect --format '{{.Id}} {{.Os}}/{{.Architecture}}' "$image" 2>/dev/null) ||
    release_die "Required release image $image is missing. Run prod/load-images.sh from the release directory."
  [[ $actual == "$expected_id linux/amd64" ]] || release_die "Release image $image does not match the pinned linux/amd64 image ID."
}

# Flush files before publishing state that depends on them, including their directory entries.
durable_sync() {
  python3 - "$@" <<'PY'
import os, sys
directories = set()
for path in sys.argv[1:]:
    with open(path, 'r+b' if os.name == 'nt' else 'rb') as file:
        os.fsync(file.fileno())
    directories.add(os.path.dirname(os.path.abspath(path)))
for directory in directories if os.name == 'posix' else ():
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)
PY
}
durable_directory() {
  python3 - "$1" <<'PY'
import os, sys
if os.name == 'posix':
    fd = os.open(sys.argv[1], os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)
PY
}
durable_copy() {
  python3 - "$1" "$2" <<'PY'
import os, shutil, sys, tempfile
source, destination = sys.argv[1:]
directory = os.path.dirname(os.path.abspath(destination))
with tempfile.NamedTemporaryFile(dir=directory, delete=False) as file:
    temporary = file.name
    try:
        with open(source, 'rb') as original:
            shutil.copyfileobj(original, file)
        file.flush()
        os.fsync(file.fileno())
    except BaseException:
        os.unlink(temporary)
        raise
try:
    os.replace(temporary, destination)
    if os.name == 'posix':
        fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
finally:
    if os.path.exists(temporary):
        os.unlink(temporary)
PY
}
