#!/usr/bin/env bash
# Safely stage and activate a compatible Rokat native release inside Debian LXC.
set -euo pipefail
umask 077

die() { printf '%s\n' "$*" >&2; exit 1; }
staged_dir=
work=
cleanup() {
  [[ -z $work ]] || rm -rf -- "$work"
  [[ -z $staged_dir ]] || rm -rf -- "$staged_dir"
}
usage() {
  printf '%s\n' 'update-container.sh list | inspect BUNDLE SHA256 | maintenance-enter | maintenance-leave' \
    'update-container.sh apply BUNDLE SHA256 BACKUP_VOLUME [--external-backup-confirmed] | rollback RELEASE_ID BACKUP_VOLUME [--external-backup-confirmed]'
}
manifest_value() {
  local key=$1 file=$2
  sed -n "s/^[[:space:]]*\"$key\":[[:space:]]*\"\([^\"]*\)\"[[:space:]]*,\{0,1\}$/\1/p" "$file" | head -n 1
}
manifest_integer() {
  local key=$1 file=$2
  sed -n "s/^[[:space:]]*\"$key\":[[:space:]]*\([0-9][0-9]*\)[[:space:]]*,\{0,1\}$/\1/p" "$file" | head -n 1
}
validate_release_version() {
  [[ $1 =~ ^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(-[0-9A-Za-z.-]+)?$ ]]
}
version_greater() {
  local candidate=$1 installed=$2 candidate_base installed_base installed_pre
  local ca cb cc ia ib ic pair left right
  validate_release_version "$candidate" && validate_release_version "$installed" || return 2
  [[ $candidate != *-* ]] || return 2
  candidate_base=${candidate%%-*}; installed_base=${installed%%-*}
  installed_pre=
  [[ $installed == *-* ]] && installed_pre=${installed#*-}
  IFS=. read -r ca cb cc <<< "$candidate_base"
  IFS=. read -r ia ib ic <<< "$installed_base"
  for pair in "$ca:$ia" "$cb:$ib" "$cc:$ic"; do
    left=${pair%%:*}; right=${pair#*:}
    ((10#$left > 10#$right)) && return 0
    ((10#$left < 10#$right)) && return 1
  done
  # A stable release sorts after a prerelease with the same numeric core.
  [[ -n $installed_pre ]]
}
check_platform() {
  (( EUID == 0 )) || die 'Run this helper as root inside the Proxmox LXC.'
  [[ $(uname -m) == x86_64 && $(dpkg --print-architecture) == amd64 ]] || die 'Only Linux amd64 is supported.'
  [[ $(systemd-detect-virt --container) == lxc ]] || die 'Run this helper inside the Rokat LXC.'
  # OS identity is local host metadata.
  source /etc/os-release
  [[ $ID == debian && $VERSION_ID == 13 ]] || die 'Only Debian 13 is supported.'
  [[ -d /opt/rokat/releases && -L /opt/rokat/current && -d /var/lib/rokat ]] ||
    die 'This does not look like a completed Rokat installation.'
}
validate_manifest() {
  local file=$1 version epoch
  [[ -s $file ]] || die "Missing release manifest: $file"
  [[ $(manifest_integer schemaVersion "$file") == 1 &&
     $(manifest_value kind "$file") == rokat-native-server &&
     $(manifest_value platform "$file") == linux/amd64 &&
     $(manifest_value runtime "$file") == linux-x64 &&
     $(manifest_value distribution "$file") == debian &&
     $(manifest_value distributionVersion "$file") == 13 &&
     $(manifest_value contractsRevision "$file") =~ ^[0-9a-f]{40}$ ]] || die 'Unsupported native bundle manifest.'
  version=$(manifest_value version "$file")
  validate_release_version "$version" || die 'Invalid SemVer in native bundle manifest.'
  epoch=$(manifest_integer databaseSchemaVersion "$file")
  [[ $epoch =~ ^[1-9][0-9]{0,8}$ ]] ||
    die 'The release has no supported databaseSchemaVersion. Updating is blocked to protect existing data.'
  [[ $(manifest_integer databaseMaintenanceVersion "$file") == 1 &&
     $(manifest_integer maintenanceGateVersion "$file") == 1 ]] ||
    die 'The release does not support safe maintenance and the access gate.'
}
validate_bundle() {
  local bundle=$1 destination=$2
  [[ -f $bundle && ! -L $bundle ]] || die 'The release archive must be a regular file.'
  mkdir -p -- "$destination"
  tar -tzf "$bundle" > "$destination/members"
  tar -tvzf "$bundle" > "$destination/member-types"
  awk 'substr($1,1,1)!="-" && substr($1,1,1)!="d" {bad=1} END {exit bad}' "$destination/member-types" ||
    die 'The release archive contains a link, device or another unsupported entry.'
  while IFS= read -r member; do
    while [[ $member == ./* ]]; do member=${member#./}; done
    member=${member%/}
    [[ -z $member || $member == . ]] && continue
    [[ $member =~ ^[A-Za-z0-9._/+@=-]+$ && $member != /* && /$member/ != */../* ]] ||
      die 'The release archive contains an unsafe path.'
    case "$member" in
      server|server/*|sfu|sfu/*|ffmpeg|ffmpeg/*|licenses|licenses/*|manifest.json|LICENSE|SOURCES.txt|dependencies.json|SHA256SUMS|share|share/*) ;;
      *) die "Unexpected release archive entry: $member." ;;
    esac
  done < "$destination/members"
  mkdir "$destination/content"
  tar -xzf "$bundle" --no-same-owner --no-same-permissions -C "$destination/content"
  local root=$destination/content
  for path in server/Rokat.Server server/libcoreclr.so server/libRokat.Native.Noise.so sfu/Rokat.Sfu sfu/librokat_pion.so \
      ffmpeg/bin/ffmpeg ffmpeg/bin/ffprobe manifest.json LICENSE dependencies.json SHA256SUMS; do
    [[ -s $root/$path ]] || die "The release archive is incomplete: $path."
  done
  (cd -- "$root" && sha256sum --check --strict --status SHA256SUMS) ||
    die 'The release archive failed its internal SHA-256 verification.'
  validate_manifest "$root/manifest.json"
  RELEASE_VERSION=$(manifest_value version "$root/manifest.json")
  [[ $RELEASE_VERSION != *-* ]] || die 'Only stable releases can be applied.'
  RELEASE_EPOCH=$(manifest_integer databaseSchemaVersion "$root/manifest.json")
  RELEASE_ID=$(sha256sum -- "$bundle"); RELEASE_ID=${RELEASE_ID%% *}; RELEASE_ID=${RELEASE_ID:0:16}
}
verify_bundle_hash() {
  local bundle=$1 expected=$2 actual
  [[ $expected =~ ^[0-9a-f]{64}$ && -f $bundle && ! -L $bundle ]] ||
    die 'A verified bundle and its signed SHA-256 are required.'
  actual=$(sha256sum -- "$bundle"); actual=${actual%% *}
  [[ $actual == "$expected" ]] || die 'The bundle does not match the signed release.'
}
# A failed switch or an intentional rollback may have retained this exact release.
# Match every byte to the freshly verified extraction, including metadata and unexpected files.
check_retained_release() {
  local retained=$1 extracted=$2 unsafe executable
  [[ -d $retained && ! -L $retained ]] || return 1
  unsafe=$(find -P "$retained" \( ! -type d ! -type f \) -print -quit) || return 1
  [[ -z $unsafe ]] || return 1
  diff -qr --no-dereference -- "$extracted" "$retained" >/dev/null || return 1
  for executable in server/Rokat.Server sfu/Rokat.Sfu ffmpeg/bin/ffmpeg ffmpeg/bin/ffprobe; do
    [[ -x $retained/$executable ]] || return 1
  done
}
check_staging_space() {
  python3 - "$1" /var/tmp /opt/rokat/releases <<'PY'
import os, shutil, sys, tarfile
bundle, temporary, releases = sys.argv[1:]
size = 0
with tarfile.open(bundle, 'r|gz') as archive:
    for member in archive:
        # Account for allocation and directory entries as well as file contents.
        size += ((member.size + 4095) // 4096) * 4096 + 4096
same = os.stat(temporary).st_dev == os.stat(releases).st_dev
required = size + max(64 * 1024**2, (size + 9) // 10)
if shutil.disk_usage(temporary).free < required:
    raise SystemExit('Insufficient space to unpack the release')
if not same and shutil.disk_usage(releases).free < required:
    raise SystemExit('Insufficient space to install the release in /opt/rokat')
PY
}
verify_backup_reference() {
  [[ $1 =~ ^[A-Za-z0-9._-]+:[A-Za-z0-9._/@:-]+$ ]] ||
    die 'A verified Proxmox backup volume reference is required.'
}
active_release() {
  local target
  target=$(readlink -- /opt/rokat/current) || die 'The active release link is unreadable.'
  [[ $target =~ ^releases/([a-f0-9]{16})$ ]] || die 'The active release link has an unexpected target.'
  ACTIVE_ID=${BASH_REMATCH[1]}
  [[ -s /opt/rokat/$target/manifest.json ]] || die 'The active release manifest is missing.'
  validate_manifest "/opt/rokat/$target/manifest.json"
  ACTIVE_VERSION=$(manifest_value version "/opt/rokat/$target/manifest.json")
  ACTIVE_EPOCH=$(manifest_integer databaseSchemaVersion "/opt/rokat/$target/manifest.json")
}
health_check() {
  local attempt
  for ((attempt=0; attempt<60; attempt++)); do
    services_active &&
      curl --fail --silent --max-time 2 "http://127.0.0.1:8081/health/ready" >/dev/null 2>&1 &&
      curl --fail --silent --max-time 2 http://127.0.0.1:5091/health >/dev/null 2>&1 && return 0
    sleep 2
  done
  return 1
}
services_active() {
  systemctl is-active --quiet rokat-server.service && systemctl is-active --quiet rokat-sfu.service
}
check_storage_layout() {
  local data secrets files sqlite path dropins links
  data=$(sed -n 's/^Rokat__DataDirectory=//p' /etc/rokat/server.env)
  secrets=$(sed -n 's/^Rokat__SecretDirectory=//p' /etc/rokat/server.env)
  files=$(sed -n 's/^Rokat__Files__RootDirectory=//p' /etc/rokat/server.env)
  sqlite=$(sed -n 's/^Rokat__Database__SqlitePath=//p' /etc/rokat/server.env)
  [[ $data == /var/lib/rokat && $secrets == /var/lib/rokat/secrets && $files == /var/lib/rokat/files ]] ||
    die 'Custom storage paths require a separate, verified backup. Automatic LXC update is blocked.'
  [[ -z $sqlite || $sqlite == /var/lib/rokat/rokat.db ]] ||
    die 'A custom SQLite path requires a separate, verified backup.'
  for path in /var/lib/rokat /var/lib/rokat/secrets /var/lib/rokat/files; do
    [[ $(realpath -e -- "$path") == "$path" ]] || die 'Symlinked storage requires a separate backup.'
  done
  command -v findmnt >/dev/null || die 'findmnt is required to verify the backup layout.'
  findmnt -rn -o TARGET | awk '$0=="/var/lib/rokat" || index($0,"/var/lib/rokat/")==1 {found=1} END {exit found}' ||
    die 'Separate mounts under Rokat storage require a separately verified backup.'
  links=$(find -P /var/lib/rokat -type l -print -quit) || die 'Could not inspect Rokat storage.'
  [[ -z $links ]] ||
    die 'Symlinks in Rokat storage require a separately verified backup.'
  dropins=$(systemctl show -p DropInPaths --value rokat-server.service)
  for path in $dropins; do
    [[ $path == /etc/systemd/system/rokat-server.service.d/90-rokat-update-maintenance.conf ]] ||
      die 'Custom server service overrides require a separately verified update plan.'
  done
}
acquire_update_lock() {
  command -v flock >/dev/null || die 'The util-linux flock command is required.'
  exec 9>/run/lock/rokat-update.lock
  flock -n 9 || die 'Another Rokat update or rollback is already running.'
}
maintenance_enter() {
  local marker=/etc/rokat/update-maintenance gate=/var/lib/rokat/.rokat-maintenance unit dir
  check_storage_layout
  [[ ! -e $marker && ! -L $marker ]] || die 'Maintenance is already active. Inspect the prior operation before continuing.'
  for unit in rokat-server.service rokat-sfu.service; do
    dir=/etc/systemd/system/$unit.d
    [[ ! -e $dir/90-rokat-update-maintenance.conf && ! -L $dir/90-rokat-update-maintenance.conf ]] ||
      die 'A maintenance drop-in already exists. Inspect the prior operation.'
  done
  if [[ ${1:-} != retained ]]; then
    [[ ! -e $gate && ! -L $gate ]] || die 'The application maintenance gate already exists. Inspect the prior operation.'
    runuser -u rokat -- /bin/sh -c 'umask 077; set -C; : > /var/lib/rokat/.rokat-maintenance' ||
      die 'Could not create the application maintenance gate safely.'
  else
    [[ -f $gate && ! -L $gate ]] || die 'The application maintenance gate is missing.'
  fi
  sync -f /var/lib/rokat
  : > "$marker"
  for unit in rokat-server.service rokat-sfu.service; do
    dir=/etc/systemd/system/$unit.d
    install -d -m 755 "$dir"
    printf '[Unit]\nConditionPathExists=!%s\n' "$marker" > "$dir/90-rokat-update-maintenance.conf"
  done
  sync -f /etc/rokat
  sync -f /etc/systemd/system
  systemctl daemon-reload || die 'Could not reload systemd. The maintenance gate remains in place.'
  # The persistent marker keeps services stopped across the vzdump restart.
  systemctl stop rokat-server.service rokat-sfu.service ||
    die 'Could not stop Rokat. Maintenance remains active; inspect systemd before resuming.'
  ! systemctl is-active --quiet rokat-server.service && ! systemctl is-active --quiet rokat-sfu.service ||
    die 'A Rokat service is still active. Maintenance remains enabled.'
}
prepare_original_hold() {
  local marker=/etc/rokat/update-maintenance gate=/var/lib/rokat/.rokat-maintenance unit dir dropin
  check_storage_layout
  if [[ -e $gate || -L $gate ]]; then
    [[ -f $gate && ! -L $gate ]] || die 'Invalid application maintenance gate.'
  else
    runuser -u rokat -- /bin/sh -c 'umask 077; set -C; : > /var/lib/rokat/.rokat-maintenance' ||
      die 'Could not create the application maintenance gate safely.'
  fi
  sync -f /var/lib/rokat
  if [[ -e $marker || -L $marker ]]; then
    [[ -f $marker && ! -L $marker && $(stat -c %u -- "$marker") == 0 ]] || die 'Invalid maintenance marker.'
  else
    (umask 077; set -C; : > "$marker") || die 'Could not create the maintenance marker.'
  fi
  for unit in rokat-server.service rokat-sfu.service; do
    dir=/etc/systemd/system/$unit.d
    dropin=$dir/90-rokat-update-maintenance.conf
    [[ ! -L $dir ]] || die 'Invalid systemd drop-in directory.'
    install -d -m 755 "$dir"
    if [[ -e $dropin || -L $dropin ]]; then
      [[ -f $dropin && ! -L $dropin && $(stat -c %u -- "$dropin") == 0 ]] &&
        printf '[Unit]\nConditionPathExists=!%s\n' "$marker" | cmp -s - "$dropin" ||
        die 'An unexpected maintenance drop-in requires inspection.'
    else
      (umask 022; set -C; printf '[Unit]\nConditionPathExists=!%s\n' "$marker" > "$dropin") ||
        die 'Could not create the maintenance drop-in.'
    fi
  done
  sync -f /etc/rokat
  sync -f /etc/systemd/system
  systemctl daemon-reload || die 'Could not reload systemd; maintenance remains active.'
  systemctl stop rokat-server.service rokat-sfu.service || die 'Could not stop services; maintenance remains active.'
  ! systemctl is-active --quiet rokat-server.service && ! systemctl is-active --quiet rokat-sfu.service ||
    die 'A service is still active; maintenance remains active.'
}
maintenance_leave() {
  local mode=${1:-verified} marker=/etc/rokat/update-maintenance gate=/var/lib/rokat/.rokat-maintenance unit target database
  local db_status db_current db_target db_provider epoch
  [[ -f $marker && ! -L $marker ]] || die 'No Rokat maintenance marker exists.'
  [[ -f $gate && ! -L $gate ]] || die 'The application maintenance gate is missing.'
  if [[ $mode == verified ]]; then
    target=$(readlink -- /opt/rokat/current)
    [[ $target =~ ^releases/[a-f0-9]{16}$ ]] || die 'Invalid active release.'
    target=/opt/rokat/$target
    epoch=$(manifest_integer databaseSchemaVersion "$target/manifest.json")
    [[ $(manifest_integer maintenanceGateVersion "$target/manifest.json") == 1 ]] ||
      die 'This release cannot be safely started behind the maintenance gate.'
    database=$(database_command "$target" check) || die 'Database compatibility could not be verified.'
    IFS=$'\t' read -r db_status db_current db_target db_provider <<< "$database"
    [[ $db_status == current && $db_current == "$epoch" && $db_target == "$epoch" ]] ||
      die 'The active release is incompatible with the database.'
  elif [[ $mode != unchanged ]]; then
    die 'Invalid maintenance exit mode.'
  fi
  rm -f -- "$marker"
  for unit in rokat-server.service rokat-sfu.service; do
    rm -f -- "/etc/systemd/system/$unit.d/90-rokat-update-maintenance.conf"
  done
  sync -f /etc/rokat || die 'Could not persist removal of the maintenance marker.'
  sync -f /etc/systemd/system || die 'Could not persist systemd service changes.'
  systemctl daemon-reload || die 'Could not reload systemd. The application gate remains in place.'
  if systemctl start rokat-sfu.service rokat-server.service && health_check; then
    rm -f -- "$gate" || die 'Could not open application access after the health check.'
    sync -f /var/lib/rokat || die 'Could not persist release of the application gate.'
    return 0
  fi
  maintenance_enter retained
  return 1
}
switch_release() {
  local target_id=$1 link_tmp=/opt/rokat/current.next
  [[ $target_id =~ ^[a-f0-9]{16}$ && -d /opt/rokat/releases/$target_id && ! -L /opt/rokat/releases/$target_id ]] ||
    die 'The requested release directory is invalid.'
  [[ ! -e $link_tmp && ! -L $link_tmp ]] || die 'An incomplete release switch needs inspection.'
  ln -s "releases/$target_id" "$link_tmp"
  mv -Tf -- "$link_tmp" /opt/rokat/current
  python3 -c 'import os; fd=os.open("/opt/rokat", os.O_RDONLY | os.O_DIRECTORY); os.fsync(fd); os.close(fd)'
}
database_command() {
  local root=$1 operation=$2 output
  [[ $(manifest_integer databaseMaintenanceVersion "$root/manifest.json") == 1 ]] ||
    die 'This release does not support safe database maintenance.'
  output=$(systemd-run --quiet --wait --pipe --collect \
    --property=User=rokat --property=Group=rokat --property=NoNewPrivileges=yes \
    --property=EnvironmentFile=/etc/rokat/server.env --property="WorkingDirectory=$root/server" \
    "$root/server/Rokat.Server" "--database-$operation") || {
      printf '%s\n' 'The database maintenance command failed. Inspect the server journal.' >&2
      return 1
    }
  python3 -c '
import json, sys
d = json.load(sys.stdin)
status, current, target, provider = (d.get(k) for k in ("status", "currentVersion", "targetVersion", "provider"))
if sys.argv[1] != "check" or status != "current" or type(current) is not int or current != target or provider not in ("sqlite", "mariadb"):
    raise SystemExit("Invalid database maintenance response")
print(status, current, target, provider, sep="\t")
' "$operation" <<< "$output"
}
list_releases() {
  local current id manifest version epoch target
  current=$(readlink -- /opt/rokat/current)
  for directory in /opt/rokat/releases/*; do
    [[ -d $directory && ! -L $directory ]] || continue
    id=${directory##*/}
    [[ $id =~ ^[a-f0-9]{16}$ && -s $directory/manifest.json ]] || continue
    manifest=$directory/manifest.json
    version=$(manifest_value version "$manifest"); epoch=$(manifest_integer databaseSchemaVersion "$manifest")
    [[ -n $version && -n $epoch ]] || continue
    target="releases/$id"
    if [[ $target == "$current" ]]; then printf '%s\t%s\t%s\tcurrent\n' "$id" "$version" "$epoch"
    else printf '%s\t%s\t%s\tprevious\n' "$id" "$version" "$epoch"; fi
  done
}

action=${1:-}
case "$action" in
  maintenance-resume-original)
    [[ $# == 5 && $2 =~ ^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(-[0-9A-Za-z.-]+)?$ &&
       $3 =~ ^[1-9][0-9]{0,8}$ && $4 =~ ^(prepared|closing|stopped|backed-up)$ &&
       $5 == --traffic-isolated ]] || { usage >&2; exit 2; }
    check_platform
    acquire_update_lock
    active_release
    [[ $ACTIVE_VERSION == "$2" && $ACTIVE_EPOCH == "$3" ]] || die 'The original release does not match the journal.'
    prepare_original_hold
    maintenance_leave unchanged || die 'Original services failed to become healthy. Maintenance remains active.'
    ;;
  list)
    [[ $# == 1 ]] || { usage >&2; exit 2; }
    check_platform
    active_release
    list_releases
    ;;
  database-status)
    [[ $# == 1 ]] || { usage >&2; exit 2; }
    check_platform
    acquire_update_lock
    active_release
    database_command "/opt/rokat/releases/$ACTIVE_ID" check
    ;;
  maintenance-cancel)
    [[ $# == 3 && $3 =~ ^[1-9][0-9]{0,8}$ ]] || { usage >&2; exit 2; }
    check_platform
    acquire_update_lock
    active_release
    [[ $ACTIVE_VERSION == "$2" && $ACTIVE_EPOCH == "$3" ]] || die 'The original release does not match the journal.'
    maintenance_leave unchanged
    ;;
  maintenance-enter|maintenance-leave)
    [[ $# == 1 ]] || { usage >&2; exit 2; }
    check_platform
    acquire_update_lock
    if [[ $action == maintenance-enter ]]; then maintenance_enter
    elif ! maintenance_leave; then
      printf '%s\n' 'Services did not become healthy. Inspect systemd logs and the database before recovery.' >&2
      exit 1
    fi
    ;;
  inspect|apply)
    if [[ $action == inspect ]]; then
      [[ $# == 3 ]] || { usage >&2; exit 2; }
    else
      [[ $# == 4 || ( $# == 5 && $5 == --external-backup-confirmed ) ]] || { usage >&2; exit 2; }
      verify_backup_reference "$4"
    fi
    check_platform
    acquire_update_lock
    active_release
    verify_bundle_hash "$2" "$3"
    check_staging_space "$2" || die 'Insufficient space to stage the release.'
    work=$(mktemp -d /var/tmp/rokat-update.XXXXXX)
    trap cleanup EXIT
    validate_bundle "$2" "$work/archive"
    if version_greater "$RELEASE_VERSION" "$ACTIVE_VERSION"; then :
    else
      result=$?
      ((result == 1)) && die 'The release is not newer than the installed version.'
      die 'Cannot safely compare release versions.'
    fi
    install_dir=/opt/rokat/releases/$RELEASE_ID
    retained=false
    if [[ -e $install_dir || -L $install_dir ]]; then
      check_retained_release "$install_dir" "$work/archive/content" ||
        die 'An existing release directory differs from the verified package. Keep it for inspection.'
      retained=true
    fi
    # The unprivileged service account needs read access to the staged executable only.
    chmod 755 "$work" "$work/archive" "$work/archive/content"
    chmod -R u=rwX,go=rX "$work/archive/content"
    database=$(database_command "$work/archive/content" check) || die 'Database compatibility check failed.'
    IFS=$'\t' read -r db_status db_current db_target db_provider <<< "$database"
    [[ $db_current == "$ACTIVE_EPOCH" && $db_target == "$RELEASE_EPOCH" ]] ||
      die 'The actual database schema does not match the installed or target release.'
    [[ $RELEASE_EPOCH == "$db_current" ]] || die 'The target does not support the installed database schema.'
    if [[ $action == inspect ]]; then
      printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$RELEASE_VERSION" "$RELEASE_EPOCH" "$RELEASE_ID" "$ACTIVE_VERSION" "$db_provider" "$db_status" "$db_current" "$RELEASE_EPOCH"
      exit 0
    fi
    [[ -f /etc/rokat/update-maintenance ]] || die 'Enter maintenance and create a verified backup before applying.'
    ! systemctl is-active --quiet rokat-server.service && ! systemctl is-active --quiet rokat-sfu.service ||
      die 'Rokat services must be stopped before switching releases.'
    [[ $db_provider != mariadb || ${5:-} == --external-backup-confirmed ]] ||
      die 'A separately verified external MariaDB backup must be confirmed before switching releases.'
    previous_id=$ACTIVE_ID
    if [[ $retained == false ]]; then
      staged_dir=$(mktemp -d "/opt/rokat/releases/.staged-$RELEASE_ID-XXXXXXXX")
      mv -T -- "$work/archive/content" "$staged_dir"
      chown -R root:root "$staged_dir"
      chmod -R u=rwX,go=rX "$staged_dir"
      chmod 755 "$staged_dir/server/Rokat.Server" "$staged_dir/sfu/Rokat.Sfu" \
        "$staged_dir/ffmpeg/bin/ffmpeg" "$staged_dir/ffmpeg/bin/ffprobe"
      mv -nT -- "$staged_dir" "$install_dir"
      [[ ! -e $staged_dir ]] || die 'A release directory collision occurred.'
      sync -f "$install_dir"
      sync -f /opt/rokat
      staged_dir=
    fi
    switch_release "$RELEASE_ID"
    if maintenance_leave; then
      printf 'Updated Rokat from %s to %s. Previous release retained at /opt/rokat/releases/%s.\n' \
        "$ACTIVE_VERSION" "$RELEASE_VERSION" "$previous_id"
    else
      # Close writes again before deciding whether binary rollback is safe.
      [[ -f /etc/rokat/update-maintenance ]] || maintenance_enter retained
      if [[ $RELEASE_EPOCH == "$ACTIVE_EPOCH" &&
            $(manifest_integer maintenanceGateVersion "/opt/rokat/releases/$previous_id/manifest.json") == 1 ]]; then
        switch_release "$previous_id"
        maintenance_leave || die 'The prior release did not become healthy. Inspect logs and restore the verified backup if needed.'
        die 'The new release failed its health check. The prior release was restored.'
      fi
      die 'The new release failed its health check. Maintenance remains active. Restore the verified backup and matching release if necessary.'
    fi
    ;;
  rollback|rollback-check)
    if [[ $action == rollback-check ]]; then [[ $# == 2 ]] || { usage >&2; exit 2; }
    else
      [[ $# == 3 || ( $# == 4 && $4 == --external-backup-confirmed ) ]] || { usage >&2; exit 2; }
      verify_backup_reference "$3"
    fi
    [[ $2 =~ ^[a-f0-9]{16}$ ]] ||
      { usage >&2; exit 2; }
    check_platform
    acquire_update_lock
    active_release
    target_dir=/opt/rokat/releases/$2
    [[ -d $target_dir && ! -L $target_dir && -s $target_dir/manifest.json ]] || die 'Unknown release ID.'
    validate_manifest "$target_dir/manifest.json"
    target_version=$(manifest_value version "$target_dir/manifest.json")
    target_epoch=$(manifest_integer databaseSchemaVersion "$target_dir/manifest.json")
    [[ $target_version != *-* && $target_epoch == "$ACTIVE_EPOCH" && $2 != "$ACTIVE_ID" ]] ||
      die 'Rollback is blocked for a prerelease, different schema, or active release.'
    version_greater "$ACTIVE_VERSION" "$target_version" ||
      die 'Use Update to verify a newer release against the signed Stable manifest.'
    database=$(database_command "$target_dir" check) || die 'The prior release cannot read the current database.'
    IFS=$'\t' read -r db_status db_current db_target db_provider <<< "$database"
    [[ $db_status == current && $db_current == "$target_epoch" && $db_target == "$target_epoch" ]] ||
      die 'The prior release is incompatible with the current database.'
    if [[ $action == rollback-check ]]; then printf '%s\t%s\t%s\n' "$target_version" "$target_epoch" "$db_provider"; exit 0; fi
    [[ -f /etc/rokat/update-maintenance ]] || die 'Enter maintenance and create a verified backup before rollback.'
    ! systemctl is-active --quiet rokat-server.service && ! systemctl is-active --quiet rokat-sfu.service ||
      die 'Rokat services must be stopped before rollback.'
    [[ $db_provider != mariadb || ${4:-} == --external-backup-confirmed ]] ||
      die 'A separately verified external MariaDB backup must be confirmed before rollback.'
    previous_id=$ACTIVE_ID
    switch_release "$2"
    if maintenance_leave; then
      printf 'Rolled back from %s to %s.\n' "$ACTIVE_VERSION" "$target_version"
    else
      [[ -f /etc/rokat/update-maintenance ]] || maintenance_enter retained
      switch_release "$previous_id"
      maintenance_leave || die 'The prior active release did not become healthy. Inspect logs before recovery.'
      die 'Rollback failed its health check. The prior active release was restored.'
    fi
    ;;
  *) usage >&2; exit 2 ;;

esac
