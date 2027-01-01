#!/usr/bin/env bash
# Manually update a Compose project using a signed stable release.
set -euo pipefail
umask 077
tool_dir=$(cd -- "$(dirname -- "$0")" && pwd)
current_bundle=$(cd -- "$tool_dir/.." && pwd)
config_dir=
releases_dir=
action=
die() { printf '%s\n' "$*" >&2; exit 1; }
usage() {
  printf '%s\n' 'update.sh --config-dir DIR [--current-bundle DIR] [--releases-dir DIR] check|apply'
}
while (($#)); do
  case "$1" in
    --config-dir|--current-bundle|--releases-dir)
      (($# >= 2)) || die "Missing value for $1."
      case "$1" in
        --config-dir) config_dir=$2 ;;
        --current-bundle) current_bundle=$2 ;;
        --releases-dir) releases_dir=$2 ;;
      esac
      shift 2 ;;
    check|apply)
      [[ -z $action && $# == 1 ]] || { usage >&2; exit 2; }
      action=$1; shift ;;
    --help|-h) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
  esac
done
[[ -n $config_dir && -n $action ]] || { usage >&2; exit 2; }
for command in python3 openssl docker flock sha256sum realpath; do
  command -v "$command" >/dev/null || die "Required command is missing: $command."
done
config_dir=$(realpath -e -- "$config_dir")
current_bundle=$(realpath -e -- "$current_bundle")
releases_dir=$(realpath -e -- "${releases_dir:-$(dirname -- "$current_bundle")}")
[[ $config_dir =~ ^/[A-Za-z0-9_./-]+$ && -f $config_dir/.env ]] || die 'Invalid configuration directory.'
[[ $releases_dir != "$config_dir" && $releases_dir != "$config_dir/"* ]] ||
  die 'Keep release bundles outside the private configuration directory.'
for directory in "$releases_dir" "$current_bundle"; do
  [[ $(stat -c %u -- "$directory") == "$(id -u)" && $((8#$(stat -c %a -- "$directory") & 022)) == 0 ]] ||
    die 'Release directories must be owned by the operator and protected from other writers.'
done
verifier="$tool_dir/../scripts/release/verify-release.py"
unpacker="$tool_dir/../scripts/release/unpack-compose.py"
journal_tool="$tool_dir/../scripts/release/update-journal.py"
[[ -f $verifier && -f $unpacker && -f $journal_tool && -f $tool_dir/release.sh && -f $current_bundle/release.env ]] || die 'Incomplete update tools or current release.'
source "$tool_dir/release.sh"
release_file="$current_bundle/release.env"
load_release_manifest || die 'The current bundle does not contain release.env.'
current_version=$ROKAT_VERSION
current_schema=$ROKAT_DATABASE_SCHEMA_VERSION
project=$(sed -n 's/^COMPOSE_PROJECT_NAME=//p' "$config_dir/.env")
[[ $project =~ ^[a-z0-9][a-z0-9_-]*$ ]] || die 'Invalid Compose project name.'
state_dir=$config_dir.update
[[ ! -L $state_dir ]] || die 'The update state directory must not be a symlink.'
if [[ ! -e $state_dir ]]; then
  mkdir -m 700 -- "$state_dir"
  durable_directory "$(dirname -- "$state_dir")"
fi
[[ -d $state_dir && $(stat -c %u -- "$state_dir") == "$(id -u)" &&
   $((8#$(stat -c %a -- "$state_dir") & 077)) == 0 ]] ||
  die 'The update state directory must be private and owned by the operator.'
exec 9> "$config_dir.lock"
flock -n 9 || die 'Another operation owns this configuration.'
journal() { python3 "$journal_tool" "$state_dir/operation.json" "$@"; }
journal finalize
[[ ! -e $state_dir/operation.json ]] ||
  die 'An interrupted update needs recovery. Inspect the update journal before continuing.'
work=$(mktemp -d "$state_dir/work.XXXXXX")
stage=
phase=initial
target_bundle=
target_manifest=
current_manifest=()
if [[ -f $state_dir/current-manifest.json ]]; then
  current_manifest=(--release-manifest "$state_dir/current-manifest.json")
fi
ops_current() {
  bash "$target_bundle/prod/operations.sh" --bundle-dir "$current_bundle" --config-dir "$config_dir" \
    "${current_manifest[@]}" "$@"
}
ops_target() {
  bash "$target_bundle/prod/operations.sh" --config-dir "$config_dir" --release-manifest "$target_manifest" "$@"
}
finish() {
  local result=$?
  trap - EXIT
  if ((result != 0)); then
    if [[ $phase == closing || $phase == stopped ]]; then
      if ops_current up && ops_current maintenance-open; then
        journal finish resumed
        printf '%s\n' 'The original release was resumed. The database was unchanged.' >&2
      else
        printf '%s\n' 'The original release was not resumed automatically. Isolate traffic and inspect the recovery journal.' >&2
      fi
    elif [[ $phase == starting ]]; then
      ops_target maintenance-stop >/dev/null 2>&1 || true
      if ops_current up && ops_current maintenance-open; then
        journal finish rolled-back "$current_version" "$current_schema"
      else
        printf '%s\n' 'Keep the gate closed and inspect the journal and backup.' >&2
      fi
    elif [[ $phase == committed ]]; then
      # The current manifest already identifies the target. Access may have opened before the failure.
      ops_target maintenance-stop >/dev/null 2>&1 || true
      printf '%s\n' 'Check the target release and its journal before reopening access.' >&2
    fi
    if [[ $phase != initial && $phase != complete && -f $state_dir/operation.json ]]; then
      journal failed || printf '%s\n' 'Could not record the failure. Inspect the recovery journal.' >&2
    fi
  fi
  if [[ -n $stage && -d $stage && ! -L $stage &&
        $(realpath -e -- "$stage") == "$releases_dir/.rokat-stage."* ]]; then rm -rf -- "$stage"; fi
  if [[ -d $work && ! -L $work && $(realpath -e -- "$work") == "$state_dir/work."* ]]; then rm -rf -- "$work"; fi
  exit "$result"
}
trap finish EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
manifest=$work/rokat-release.json
python3 "$verifier" fetch --output "$manifest" --state "$state_dir/stable.json"
fields=$(python3 "$verifier" fields "$manifest")
IFS=$'\t' read -r target_version target_schema server_image sfu_image <<< "$fields"
printf 'Installed: %s\nStable: %s\nDatabase schema: %s -> %s\n' \
  "$current_version" "$target_version" "$current_schema" "$target_schema"
if python3 "$verifier" is-newer "$manifest" "$current_version"; then :
else
  result=$?
  ((result == 3)) && { printf '%s\n' 'The installed release is at least as new as Stable.'; exit 0; }
  die 'Could not compare release versions.'
fi
[[ $action == apply ]] || exit 0
[[ $current_schema == "$target_schema" ]] || die 'Database schema changes require a fresh installation.'
resolve_release_image_ids
current_server_id=$ROKAT_SERVER_IMAGE_ID
current_sfu_id=$ROKAT_SFU_IMAGE_ID
for service in rokat-server rokat-sfu; do
  container=$(docker ps -q --filter "label=com.docker.compose.project=$project" \
    --filter "label=com.docker.compose.service=$service")
  [[ $container =~ ^[0-9a-f]{12,64}$ ]] || die "Expected exactly one running $service container."
  actual=$(docker inspect --format '{{.Image}} {{.State.Running}}' "$container")
  if [[ $service == rokat-server ]]; then expected=$current_server_id; else expected=$current_sfu_id; fi
  [[ $actual == "$expected true" ]] || die "The running $service does not match the selected current bundle."
done
printf '%s\n' 'Updating interrupts active calls and connections.'
printf 'Recovery: keep %s and the backup in %s. Verify the backup in an isolated project.\n' \
  "$current_bundle" "$state_dir"
read -r -p 'Download, back up and update this project? [y/N] ' answer
[[ $answer == y || $answer == Y ]] || die 'Update cancelled.'
asset=$(python3 "$verifier" asset "$manifest" compose)
IFS=$'\t' read -r name _ _ <<< "$asset"
python3 "$verifier" download "$manifest" compose "$work/$name"
root=${name%.tar.gz}
stage=$(mktemp -d "$releases_dir/.rokat-stage.XXXXXX")
python3 "$unpacker" "$work/$name" "$stage" "$root"
target_bundle=$releases_dir/$root
if [[ -e $target_bundle || -L $target_bundle ]]; then
  # Never overwrite a retained release or an earlier failed staging attempt.
  target_bundle=$releases_dir/$root-retry-$(date -u +%Y%m%dT%H%M%SZ)-$BASHPID
  [[ ! -e $target_bundle && ! -L $target_bundle ]] || die 'A release directory collision occurred.'
fi
(cd -- "$stage/$root" && sha256sum --check --strict --status SHA256SUMS) || die 'The Compose bundle failed its internal checksum check.'
(
  release_file="$stage/$root/release.env"
  load_release_manifest || die 'The downloaded bundle does not contain release.env.'
  [[ $ROKAT_VERSION == "$target_version" && $ROKAT_DATABASE_SCHEMA_VERSION == "$target_schema" ]] ||
    die 'The downloaded bundle does not match the signed version and schema.'
)
docker pull "$server_image"
docker pull "$sfu_image"
mv -- "$stage/$root" "$target_bundle"
if [[ $(uname -s) == Linux ]]; then sync -f "$target_bundle"; fi
durable_copy "$manifest" "$state_dir/target-manifest.json"
target_manifest=$state_dir/target-manifest.json
# The target script verifies the signed identity and pinned image IDs again.
database=$(ops_target maintenance-check)
IFS=$'\t' read -r db_status db_current db_target db_provider <<< "$database"
[[ $db_current == "$current_schema" && $db_target == "$target_schema" && $db_provider =~ ^(sqlite|mariadb)$ ]] ||
  die 'The actual database schema differs from the selected release.'
backup=$state_dir/backup-$(date -u +%Y%m%dT%H%M%SZ)-$current_version.tar.gz
[[ ! -e $backup ]] || die 'The backup destination already exists.'
ops_current space-check "$backup"
journal compose "$current_version" "$target_version" "$current_schema" "$target_schema" \
  "$current_bundle" "$target_bundle" "$backup" "$state_dir/current-manifest.json" "$manifest" \
  "$current_server_id" "$current_sfu_id"
phase=closing
journal phase closing
ops_current maintenance-stop
phase=stopped
journal phase stopped
ops_current backup "$backup"
[[ -s $backup ]] || die 'The backup is empty.'
ops_current verify-backup "$backup"
sha256sum -- "$backup" > "$backup.sha256"
durable_sync "$backup" "$backup.sha256"
database=$(ops_target maintenance-check)
IFS=$'\t' read -r db_status db_current db_target db_provider <<< "$database"
[[ $db_status == current && $db_current == "$target_schema" ]] || die 'Database schema changed.'
phase=starting
journal phase starting
ops_target up
# Persist the verified release before opening application access.
if [[ -f $state_dir/current-manifest.json ]]; then
  durable_copy "$state_dir/current-manifest.json" "$state_dir/previous-manifest.json"
fi
durable_copy "$manifest" "$state_dir/current-manifest.json"
phase=committed
journal phase committed
ops_target maintenance-open
phase=complete
journal finish updated "$target_version" "$target_schema"
printf 'Updated to %s. Database schema: %s. Backup: %s\n' "$target_version" "$target_schema" "$backup"
