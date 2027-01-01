#!/usr/bin/env bash
# Operate a production project and back up persistent state with stopped writers.
set -euo pipefail
umask 077
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
source "$script_dir/release.sh"
# Pair each release's maintenance commands with its own Compose definitions.
if [[ ${1:-} == --bundle-dir ]]; then
  (($# >= 2)) && [[ -n $2 ]] || { printf '%s\n' 'Missing bundle directory.' >&2; exit 2; }
  release_file="$2/release.env"
  load_release_manifest || release_die 'Missing release.env in selected bundle.'
  exec bash -- "$2/prod/operations.sh" "${@:3}"
fi
deploy_dir=$(cd -- "$script_dir/.." && pwd)
config_dir="$script_dir/config"
project_name=
project_override=false
helper_image=
sfu_image=
sfu_revision=
server_image=
server_image_pull_policy=missing
bundle_mode=false
release_manifest=
inherited_lock=false
udp_receive_limit_minimum=2097152
udp_receive_limit_at_start=unknown
die() { printf '%s\n' "$*" >&2; exit 1; }
# shellcheck source=network.sh
source "$script_dir/network.sh"
if load_release_manifest; then bundle_mode=true; fi
usage() {
  printf '%s\n' 'operations.sh [--bundle-dir DIR] --config-dir DIR [--project-name NAME] [--release-manifest FILE] up|down|status|validate|backup FILE.tar.gz|verify-backup FILE.tar.gz|restore FILE.tar.gz|rotate-token-key|show-setup-password|show-invite|assign-creator PROFILE_ID'
  printf '%s\n' 'For a new MariaDB installation, run init.sh with --database-provider mariadb.'
}
while (($#)); do
  case "$1" in
    --help) usage; exit 0 ;;
    --config-dir|--project-name|--release-manifest)
      (($# >= 2)) || die "Missing value for $1."
      case "$1" in
        --config-dir) config_dir=$2 ;;
        --project-name) project_name=$2; project_override=true ;;
        --release-manifest) release_manifest=$2 ;;
      esac
      shift 2 ;;
    *) break ;;
  esac
done
(($# >= 1)) || { usage; exit 1; }
operation=$1
shift
config_dir=$(realpath -m -- "$config_dir")
[[ $config_dir =~ ^/[A-Za-z0-9_./-]+$ ]] || die 'Use an absolute configuration path containing only letters, numbers, dot, slash, underscore and hyphen.'
command -v docker >/dev/null || die 'Docker is required.'
command -v flock >/dev/null || die 'flock is required.'
case "$operation" in
  up|down|backup|restore|rotate-token-key|assign-creator|maintenance-stop|maintenance-open|maintenance-check|restore-check|space-check|recover-up|recover-open)
    if [[ $operation == restore ]]; then mkdir -p -- "$(dirname -- "$config_dir")"; fi
    [[ -d $(dirname -- "$config_dir") ]] || die 'Configuration parent directory does not exist.'
    if [[ -e /proc/$$/fd/9 && /proc/$$/fd/9 -ef "$config_dir.lock" ]]; then
      inherited_lock=true
    else
      exec 9> "$config_dir.lock"
    fi
    flock -n 9 || die 'Another operation owns this configuration; try again after it finishes.'
    ;;
esac
if [[ -z $release_manifest && -f $config_dir.update/current-manifest.json ]]; then
  release_manifest=$config_dir.update/current-manifest.json
fi
if [[ -n $release_manifest ]]; then
  [[ $bundle_mode == true ]] || die 'A signed release manifest requires a release bundle.'
  [[ ${ROKAT_MAINTENANCE_GATE_VERSION:-0} == 1 ]] || die 'The release does not support the maintenance access gate.'
  verifier="$script_dir/../scripts/release/verify-release.py"
  python3 "$verifier" match "$release_manifest" "$ROKAT_VERSION" "$ROKAT_DEPLOY_REVISION" \
    "$ROKAT_DATABASE_SCHEMA_VERSION" || die 'The release bundle does not match the signed manifest.'
  signed_fields=$(python3 "$verifier" fields "$release_manifest") || die 'Invalid signed release manifest.'
  IFS=$'\t' read -r _ _ signed_server_image signed_sfu_image <<< "$signed_fields"
fi
if [[ ( $operation == up || $operation == recover-* ) && -e $config_dir.update/operation.json && $inherited_lock != true ]]; then
  python3 "$script_dir/../scripts/release/update-journal.py" "$config_dir.update/operation.json" finalize
  if [[ $operation == up && -e $config_dir.update/operation.json ]]; then
    die 'An interrupted update requires recovery. Inspect the update journal before starting services.'
  elif [[ $operation == recover-* && ! -e $config_dir.update/operation.json ]]; then
    printf '%s\n' 'The completed operation has been archived. Check last-operation.json.'
    exit 0
  fi
fi
compose_version=$(docker compose version --short 2>/dev/null) || die 'Docker Compose 2.24 or newer is required.'
[[ ${compose_version#v} =~ ^([0-9]+)\.([0-9]+)\. ]] &&
  ((10#${BASH_REMATCH[1]} > 2 || (10#${BASH_REMATCH[1]} == 2 && 10#${BASH_REMATCH[2]} >= 24))) ||
  die 'Docker Compose 2.24 or newer is required.'
value() { sed -n "s/^$1=//p" "$config_dir/.env"; }
managed_database_provider() {
  local file=$1 provider
  local -a providers
  mapfile -t providers < <(sed -n 's/^ROKAT_DATABASE_PROVIDER=//p' "$file")
  (( ${#providers[@]} == 1 )) || die 'Expected exactly one ROKAT_DATABASE_PROVIDER setting.'
  provider=${providers[0],,}
  [[ $provider == sqlite || $provider == mariadb ]] || die 'Set ROKAT_DATABASE_PROVIDER to sqlite or mariadb.'
  if grep -q '^ROKAT_MARIADB_CONNECTION_STRING=' "$file"; then
    die 'Managed deployments do not accept ROKAT_MARIADB_CONNECTION_STRING. Use MARIADB_DATABASE and MARIADB_USER.'
  fi
  printf '%s\n' "$provider"
}
sfu_manifest_value() { sed -n "s/^[[:space:]]*\"$1\":[[:space:]]*\"\([^\"]*\)\".*/\1/p" "$script_dir/sfu-source.json"; }
require_deployment_images() {
  local actual_revision
  if [[ $bundle_mode == true ]]; then
    if [[ -n $release_manifest ]]; then
      verify_release_image "$server_image" "$ROKAT_SERVER_IMAGE_ID"
      verify_release_image "$sfu_image" "$ROKAT_SFU_IMAGE_ID"
    else
      verify_release_images
    fi
    return
  fi
  actual_revision=$(docker image inspect --format '{{ index .Config.Labels "org.opencontainers.image.revision" }}' "$sfu_image" 2>/dev/null) ||
    die "Local SFU image $sfu_image is missing. Import it with docker load."
  [[ $actual_revision == "$sfu_revision" ]] || die 'The local SFU image does not match the pinned source revision. Import the matching image.'
}
set_env_value() {
  local file=$1 key=$2 replacement=$3 line found=false
  while IFS= read -r line || [[ -n $line ]]; do
    case "$line" in
      "$key="*) printf '%s=%s\n' "$key" "$replacement"; found=true ;;
      *) printf '%s\n' "$line" ;;
    esac
  done < "$file" > "$file.rewriting"
  if [[ $found == false ]]; then printf '%s=%s\n' "$key" "$replacement" >> "$file.rewriting"; fi
  mv -- "$file.rewriting" "$file"
}
database_provider=sqlite
state_suffixes=()
configure() {
  [[ -f $config_dir/.env ]] || die 'Initialize the configuration first.'
  if [[ $operation == up || $operation == recover-up || $operation == validate ]]; then
    load_network "$config_dir"
  else
    # Backups and recovery must remain available during a DNS outage.
    load_network "$config_dir" syntax
  fi
  if [[ -z $project_name ]]; then project_name=$(value COMPOSE_PROJECT_NAME); fi
  [[ $project_name =~ ^[a-z0-9][a-z0-9_-]*$ && $project_name == "$(value COMPOSE_PROJECT_NAME)" ]] ||
    die 'The selected project does not match the configuration.'
  if [[ $bundle_mode == true ]]; then
    resolve_release_image_ids
    server_image=$ROKAT_SERVER_IMAGE
    helper_image=$ROKAT_SERVER_IMAGE_ID
    server_image_pull_policy=never
    sfu_image=$ROKAT_SFU_IMAGE
    if [[ -n $release_manifest ]]; then
      server_image=$signed_server_image
      sfu_image=$signed_sfu_image
    fi
  else
    server_image=$(value ROKAT_IMAGE)
    helper_image=$server_image
    sfu_revision=$(sfu_manifest_value revision)
    if [[ $sfu_revision == HEAD ]]; then
      source_dir=$(cd -- "$deploy_dir/.." && pwd)
      sfu_revision=$(git -C "$source_dir" rev-parse HEAD 2>/dev/null) || die 'The SFU source revision could not be resolved from the server Git checkout.'
    fi
    sfu_image=$(value ROKAT_SFU_IMAGE)
    sfu_image=${sfu_image:-$(sfu_manifest_value image)}
    [[ $server_image =~ ^[A-Za-z0-9][A-Za-z0-9._/@:-]*$ ]] || die 'Set ROKAT_IMAGE in the private .env.'
    [[ $sfu_revision =~ ^[0-9a-f]{40}$ ]] || die 'Invalid pinned SFU revision in sfu-source.json.'
    [[ $sfu_image =~ ^[A-Za-z0-9][A-Za-z0-9._/@:-]+$ ]] || die 'Invalid ROKAT_SFU_IMAGE.'
  fi
  database_provider=$(managed_database_provider "$config_dir/.env")
  case "$database_provider" in
    sqlite)
      base_compose="$script_dir/compose.yaml"
      state_suffixes=(data)
      ;;
    mariadb)
      mariadb_database=$(value MARIADB_DATABASE)
      mariadb_user=$(value MARIADB_USER)
      mariadb_database=${mariadb_database:-rokat}
      mariadb_user=${mariadb_user:-rokat}
      [[ $mariadb_database =~ ^[A-Za-z0-9_]{1,64}$ && $mariadb_user =~ ^[A-Za-z0-9_]{1,64}$ && ${mariadb_user,,} != root ]] || die 'Use non-root MariaDB database/user names containing 1-64 letters, digits or underscores.'
      base_compose="$script_dir/compose.mariadb.yaml"
      state_suffixes=(data mariadb-data)
      ;;
  esac
  if [[ $bundle_mode == true ]]; then
    case "$operation" in
      validate|status|show-invite|restore) return 0 ;;
      up|down|backup|space-check|rotate-token-key|assign-creator|maintenance-*|restore-check|recover-*|show-setup-password)
        if [[ $operation == up && -f $config_dir/.rokat-new && $(cat "$config_dir/.rokat-new") == "$project_name" ]]; then
          python3 "$script_dir/compose-project.py" new "$project_name" ||
            die 'The new project name is no longer free. Inspect its containers and data before continuing.'
        else
          python3 "$script_dir/compose-project.py" managed "$project_name" "$database_provider" \
            "$ROKAT_SERVER_IMAGE_ID" "$ROKAT_SFU_IMAGE_ID" "$operation" ||
            die 'The selected project, volumes or images could not be verified. Nothing was changed.'
        fi
        ;;
    esac
  fi
}
# Both base files work on their own. Only script-managed projects
# need the private settings, verified image references and host port overrides.
# Leave interpolation to Compose so secrets are never written to the override.
write_managed_override() {
  cat <<'YAML'
services:
  rokat-server:
    image: ${ROKAT_IMAGE:?}
    platform: linux/amd64
    pull_policy: ${ROKAT_IMAGE_PULL_POLICY:?}
    ports:
      - "${ROKAT_BIND_IP:?}:${ROKAT_SERVER_PORT:-5080}:8080/tcp"
      - "${ROKAT_MEDIA_BIND_IP:?}:7882:7882/udp"
      - "${ROKAT_MEDIA_BIND_IP:?}:${ROKAT_TURN_UDP_PORT:?}:3478/udp"
      - "${ROKAT_MEDIA_BIND_IP:?}:${ROKAT_TURN_RELAY_PORT_RANGE:?}:${ROKAT_TURN_RELAY_PORT_RANGE:?}/udp"
YAML
  if [[ $network_turn_tls_port != 0 ]]; then
    echo '      - "${ROKAT_MEDIA_BIND_IP:?}:${ROKAT_TURN_TLS_PORT:?}:${ROKAT_TURN_TLS_PORT:?}/tcp"'
  fi
  cat <<'YAML'
    environment:
      Rokat__PublicServerUrl: ${ROKAT_PUBLIC_SERVER_URL:?}
YAML
  if [[ $network_public_url == https://* ]]; then
    cat <<'YAML'
      Rokat__MediaIp: ${NODE_IP:?}
      Rokat__TrustedProxyIp: ${ROKAT_TRUSTED_PROXY_IP:?}
YAML
  fi
  cat <<'YAML'
      DirectMessages__StunPort: ${ROKAT_STUN_PORT:?}
      DirectMessages__StunHost: ${ROKAT_STUN_HOST:?}
      DirectMessages__TurnHost: ${NODE_IP:?}
      DirectMessages__TurnUdpPort: ${ROKAT_TURN_UDP_PORT:?}
      DirectMessages__TurnRelayPortRange: ${ROKAT_TURN_RELAY_PORT_RANGE:?}
      ROKAT_TURN_TLS_PORT: "${ROKAT_TURN_TLS_PORT:-0}"
YAML
  if [[ $network_turn_tls_port != 0 ]]; then
    echo '      ROKAT_TURN_TLS_HOST: ${ROKAT_TURN_HOST:?}'
  fi
  if [[ $database_provider == mariadb ]]; then
    echo '      Rokat__Database__MariaDb__ConnectionString: Server=mariadb;Port=3306;Database=${MARIADB_DATABASE:-rokat};User ID=${MARIADB_USER:-rokat};SslMode=Disabled'
  fi
  cat <<'YAML'
  rokat-sfu:
    image: ${ROKAT_SFU_IMAGE:?}
    platform: linux/amd64
    pull_policy: never
    labels:
      io.rokat.sfu.udp-receive-limit: "${ROKAT_SFU_UDP_RECEIVE_LIMIT_AT_START:-unknown}"
YAML
  if [[ $network_turn_tls_port != 0 ]]; then
    cat <<'YAML'
      rokat.sfu.turn-tls-sha256: ${ROKAT_SFU_TURN_TLS_SHA256:?}
    environment:
      ROKAT_SFU_TURN_TLS_ADDR: ${ROKAT_SFU_TURN_TLS_ADDR:?}
    volumes:
      - type: bind
        source: ${ROKAT_CONFIG_DIR:?}/turn-tls
        target: /etc/rokat/turn-tls
        read_only: true
        bind:
          create_host_path: false
YAML
  fi
  if [[ $database_provider == mariadb ]]; then
    cat <<'YAML'
  mariadb:
    environment:
      MARIADB_DATABASE: ${MARIADB_DATABASE:-rokat}
      MARIADB_USER: ${MARIADB_USER:-rokat}
    # Keep the maintenance client's temporary credentials in memory.
    tmpfs:
      - /run/rokat:mode=0700,size=1m
    configs:
      - source: mariadb-maintenance
        target: /usr/local/bin/rokat-mariadb-maintenance.sh
configs:
  mariadb-maintenance:
    file: ./mariadb-maintenance.sh
secrets:
  mariadb_root_password:
    file: ${MARIADB_ROOT_PASSWORD_FILE:?}
  mariadb_password:
    file: ${MARIADB_PASSWORD_FILE:?}
YAML
  fi
}
compose() (
  local turn_tls_addr turn_tls_sha256 key
  local scratch
  local -a unset_environment=()
  local -a command=(docker compose)
  scratch=$(mktemp -d) || die 'Could not create a private Compose directory.'
  trap 'rm -f -- "$scratch"/{proxy,ports,managed}.yaml; rmdir -- "$scratch"' EXIT
  local -a compose_files=(-f "$base_compose" -f "$scratch/proxy.yaml")
  if [[ $network_turn_tls_port != 0 ]]; then
    compose_files+=(-f "$script_dir/compose.turn-tls.yaml")
  fi
  # One-off maintenance commands use their own network while the server is stopped.
  if [[ $network_turn_local_route == true && $1 != run ]]; then
    compose_files+=(-f "$script_dir/compose.turn-local-route.yaml")
  fi
  # Clear manual inputs before merging. Noise must not inherit Caddy settings.
  cat > "$scratch/proxy.yaml" <<'YAML'
services:
  rokat-server:
    environment:
      Rokat__TrustedProxyIp: !reset null
      Rokat__MediaIp: !reset null
YAML
  cat > "$scratch/ports.yaml" <<'YAML'
services:
  rokat-server:
    ports: !reset []
YAML
  write_managed_override > "$scratch/managed.yaml" || die 'Could not prepare Compose settings.'
  compose_files+=(-f "$scratch/ports.yaml" -f "$scratch/managed.yaml")
  if [[ $1 == --startup-timeout ]]; then
    command=(timeout --kill-after=5s "$2" "${command[@]}")
    shift 2
  fi
  turn_tls_addr=
  turn_tls_sha256=
  if [[ $network_turn_tls_port != 0 ]]; then
    turn_tls_addr="0.0.0.0:$network_turn_tls_port"
    turn_tls_sha256=unavailable
    if [[ -s $config_dir/turn-tls/cert.pem && -s $config_dir/turn-tls/key.pem ]]; then
      turn_tls_sha256=$(cat -- "$config_dir/turn-tls/cert.pem" "$config_dir/turn-tls/key.pem" | sha256sum)
      turn_tls_sha256=${turn_tls_sha256%% *}
    fi
  fi
  # Let Compose interpolate deployment settings from the selected private configuration.
  while IFS= read -r key; do
    case "$key" in
      ROKAT_*|MARIADB_*|BIND_IP|NODE_IP|COMPOSE_PROFILES) unset_environment+=(-u "$key") ;;
    esac
  done < <(compgen -e)
  env "${unset_environment[@]}" \
    COMPOSE_ANSI=never COMPOSE_PROJECT_NAME="$project_name" ROKAT_CONFIG_DIR="$config_dir" \
    ROKAT_IMAGE="$server_image" ROKAT_IMAGE_PULL_POLICY="$server_image_pull_policy" ROKAT_SFU_IMAGE="$sfu_image" \
    ROKAT_SFU_UDP_RECEIVE_LIMIT_AT_START="$udp_receive_limit_at_start" \
    ROKAT_BIND_IP="$network_rokat_bind_ip" ROKAT_MEDIA_BIND_IP="$network_bind_ip" \
    NODE_IP="$network_node_ip" ROKAT_SFU_TURN_TLS_ADDR="$turn_tls_addr" \
    ROKAT_SFU_TURN_TLS_SHA256="$turn_tls_sha256" \
    ROKAT_STUN_HOST="$network_stun_host" ROKAT_STUN_PORT="$network_stun_port" \
    ROKAT_TURN_HOST="$network_turn_host" ROKAT_TURN_UDP_PORT="$network_turn_port" \
    ROKAT_TURN_RELAY_PORT_RANGE="$network_turn_relay_range" \
    ROKAT_TURN_TLS_PORT="$network_turn_tls_port" \
    "${command[@]}" --env-file "$config_dir/.env" --project-name "$project_name" "${compose_files[@]}" "$@"
)
check_service_health() {
  local health service
  health=$(compose ps --format '{{.Service}} {{.Health}}' rokat-server rokat-sfu) || return 1
  for service in rokat-server rokat-sfu; do
    if ! grep -Fxq "$service healthy" <<< "$health"; then
      printf '%s did not become healthy.\n' "$service" >&2
      return 1
    fi
  done
  # Individual health checks can both pass in different network namespaces
  # after a manual restart of the server alone.
  if ! compose exec -T --user 1654:1654 rokat-server \
      curl --noproxy '*' --fail --silent --max-time 3 --output /dev/null http://127.0.0.1:5091/health; then
    printf '%s\n' 'The server cannot reach the SFU on loopback. Run down and up together for this project.' >&2
    return 1
  fi
}
check_running_release_images() {
  local service container actual expected
  for service in rokat-server rokat-sfu; do
    container=$(docker ps -q --filter "label=com.docker.compose.project=$project_name" \
      --filter "label=com.docker.compose.service=$service") || return 1
    [[ $container =~ ^[0-9a-f]{12,64}$ ]] || return 1
    actual=$(docker inspect --format '{{.Image}} {{.State.Running}}' "$container") || return 1
    if [[ $service == rokat-server ]]; then expected=$ROKAT_SERVER_IMAGE_ID; else expected=$ROKAT_SFU_IMAGE_ID; fi
    [[ $actual == "$expected true" ]] || return 1
  done
}
recovery_binding() {
  python3 - "$1" "$config_dir.update/operation.json" "$deploy_dir" "$release_manifest" \
    "$ROKAT_SERVER_IMAGE_ID" "$ROKAT_SFU_IMAGE_ID" <<'PY'
import hashlib, json, os, sys, tempfile
mode, journal, bundle, manifest, server, sfu = sys.argv[1:]
with open(journal) as file:
    data = json.load(file)
bundle = os.path.realpath(bundle)
with open(manifest, 'rb') as file:
    digest = hashlib.sha256(file.read()).hexdigest()
allowed = any(isinstance(data.get(path), str) and os.path.realpath(data[path]) == bundle
              and data.get(hash_key) == digest for path, hash_key in
              (('currentBundle', 'currentManifestSha256'), ('targetBundle', 'targetManifestSha256')))
if not allowed:
    raise SystemExit('The selected bundle and manifest are not bound to this update journal.')
binding = dict(bundle=bundle, manifestSha256=digest, serverImageId=server, sfuImageId=sfu)
if mode == 'authorize':
    pass
elif mode == 'verify':
    if data.get('recovery') != binding:
        raise SystemExit('Recovery must first start this exact bundle with recover-up.')
elif mode == 'record':
    data['recovery'] = binding
    directory = os.path.dirname(journal)
    with tempfile.NamedTemporaryFile(mode='w', dir=directory, delete=False) as file:
        json.dump(data, file)
        file.flush()
        os.fsync(file.fileno())
        temporary = file.name
    os.replace(temporary, journal)
    if os.name == 'posix':
        descriptor = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)
else:
    raise SystemExit('Unknown recovery binding operation.')
PY
}
prepare_local_udp_receive_limit() {
  local limit context endpoint config
  if [[ -n ${DOCKER_HOST:-} && -z ${DOCKER_CONTEXT:-} ]]; then
    endpoint=$DOCKER_HOST
  else
    context=$(docker context show 2>/dev/null) || return 0
    endpoint=$(docker context inspect --format '{{.Endpoints.docker.Host}}' "$context" 2>/dev/null) || return 0
  fi
  # Configure this host only when deployment uses its system Docker Engine.
  case "$endpoint" in unix:///var/run/docker.sock|unix:///run/docker.sock) ;; *) return 0 ;; esac
  [[ -S ${endpoint#unix://} ]] || return 0

  limit=$(sysctl -n net.core.rmem_max 2>/dev/null) || return 0
  [[ $limit =~ ^[0-9]+$ ]] || return 0
  udp_receive_limit_at_start=$((limit < udp_receive_limit_minimum ? limit : udp_receive_limit_minimum))
  ((EUID == 0 && limit < udp_receive_limit_minimum)) || return 0
  if ! sysctl -w "net.core.rmem_max=$udp_receive_limit_minimum" >/dev/null 2>&1; then
    printf 'Warning: could not raise net.core.rmem_max on the Docker host.\n' >&2
    return 0
  fi
  udp_receive_limit_at_start=$udp_receive_limit_minimum
  printf 'Raised Docker host net.core.rmem_max from %s to %s bytes.\n' "$limit" "$udp_receive_limit_minimum"

  # Give other sysctl.d files their normal precedence over the deployment default.
  config=/etc/sysctl.d/00-rokat-docker-udp.conf
  if [[ ! -e $config && ! -L $config ]] && ! (
    umask 022
    set -o noclobber
    printf '# UDP receive buffer ceiling for Rokat SFU.\nnet.core.rmem_max = %s\n' "$udp_receive_limit_minimum" > "$config"
  ); then
    printf 'Warning: could not persist the UDP receive limit in %s.\n' "$config" >&2
  fi
}
warn_low_udp_receive_limit() {
  local limit
  limit=$(compose exec -T rokat-sfu /bin/cat /proc/sys/net/core/rmem_max 2>/dev/null) || return 0
  if [[ $limit =~ ^[0-9]+$ ]] && ((limit < udp_receive_limit_minimum)); then
    printf 'Warning: SFU net.core.rmem_max is %s bytes. For full UDP receive buffers, allow at least %s bytes in the Docker host kernel and recreate the SFU sockets.\n' \
      "$limit" "$udp_receive_limit_minimum" >&2
  fi
}
running=()
staging=
backup_partial=
restored_volumes=()
restore_config_owned=false
restore_config_existed=false
restore_database_started=false
database_temporary=false
finish_restore() {
  local result=$? volume
  trap - EXIT
  if ((result != 0)); then
    if [[ $restore_database_started == true ]]; then
      compose down >/dev/null 2>&1 || printf '%s\n' 'Could not remove the isolated restore containers; remove them before retrying.' >&2
    fi
    for volume in "${restored_volumes[@]}"; do
      docker volume rm "$volume" >/dev/null 2>&1 || printf 'Could not remove partial restore volume %s; remove it before retrying.\n' "$volume" >&2
    done
    if [[ $restore_config_owned == true ]]; then
      # This path passed the absolute-path validation and was empty before this restore.
      [[ $config_dir != / ]] || exit 1
      rm -rf -- "$config_dir"
      if [[ $restore_config_existed == true ]]; then mkdir -m 700 -- "$config_dir"; fi
    fi
  fi
  if [[ -n $staging ]]; then rm -rf -- "$staging"; fi
  exit "$result"
}
restart_previous() {
  local result=$?
  trap - EXIT
  if [[ $database_temporary == true ]]; then
    if ! compose stop mariadb; then
      printf '%s\n' 'Could not stop the temporary database; use status/down to recover.' >&2
      result=1
    fi
  fi
  if ((${#running[@]})); then
    if ! compose start "${running[@]}"; then
      printf '%s\n' 'Could not restart every previously running service; use status/up to recover.' >&2
      result=1
    fi
  fi
  if [[ -n $backup_partial ]]; then rm -f -- "$backup_partial"; fi
  if [[ -n $staging ]]; then rm -rf -- "$staging"; fi
  exit "$result"
}
stop_writers() {
  local services
  trap restart_previous EXIT
  services=$(compose ps --services --filter status=running)
  mapfile -t running < <(printf '%s\n' "$services" | sed '/^$/d')
  if ((${#running[@]})); then compose stop "${running[@]}"; fi
}
valid_members() {
  local file=$1 compressed=$2 path
  local -a list=(-tf) verbose=(-tvf)
  if [[ $compressed == true ]]; then list=(-tzf); verbose=(-tvzf); fi
  # A backup contains only directories and regular files, never links or devices.
  tar "${verbose[@]}" "$file" | awk 'substr($1,1,1)!="-" && substr($1,1,1)!="d" {bad=1} END {exit bad}' || return 1
  while IFS= read -r path; do
    [[ $path != /* && /$path/ != */../* ]] || return 1
  done < <(tar "${list[@]}" "$file")
}
# Match Docker Compose's default names, including for standalone installations.
state_volume() {
  case "$1" in
    data) printf '%s_rokat-data' "$project_name" ;;
    mariadb-data) printf '%s_mariadb-data' "$project_name" ;;
    *) die 'Unknown persistent volume.' ;;
  esac
}
create_state_volume() {
  docker volume create --label "com.docker.compose.project=$project_name" \
    --label "com.docker.compose.volume=$1" "$(state_volume "$2")" >/dev/null
}
volume_archive() {
  local volume=$1 file=$2
  docker run --rm --platform linux/amd64 --user 0:0 --entrypoint /bin/sh \
    -v "$volume:/source:ro" -v "$staging:/backup" "$helper_image" \
    -c 'cd /source && tar -cf "/backup/$1" .' sh "$file"
}
volume_restore() {
  local volume=$1 file=$2 owner=$3
  create_state_volume rokat-data data
  restored_volumes+=("$volume")
  docker run --rm --platform linux/amd64 --user 0:0 --entrypoint /bin/sh \
    -v "$volume:/target" -v "$staging:/backup:ro" "$helper_image" \
    -c 'cd /target && tar -xpf "/backup/$1" && chown -R "$2" /target' sh "$file" "$owner"
}
wait_mariadb() {
  local attempt
  for ((attempt = 0; attempt < 60; attempt++)); do
    if compose exec -T mariadb healthcheck.sh --connect --innodb_initialized >/dev/null 2>&1; then return 0; fi
    sleep 2
  done
  die 'MariaDB did not become ready; inspect the database service logs.'
}
database_operation() {
  local operation=$1 output
  require_deployment_images
  output=$(compose run --rm --no-deps -T rokat-server "--database-$operation") ||
    die 'The database maintenance command failed.'
  python3 -c '
import json, sys
d = json.load(sys.stdin)
operation, expected = sys.argv[1], int(sys.argv[2])
status, current, target, provider = (d.get(k) for k in ("status", "currentVersion", "targetVersion", "provider"))
if operation != "check" or status != "current" or type(current) is not int or current != target or target != expected or provider not in ("sqlite", "mariadb"):
    raise SystemExit("Invalid database maintenance response")
print(status, current, target, provider, sep="\t")
' "$operation" "$ROKAT_DATABASE_SCHEMA_VERSION" <<< "$output" ||
    die 'The database maintenance response was invalid.'
}
close_application_gate() {
  require_deployment_images
  docker volume inspect "${project_name}_rokat-data" >/dev/null 2>&1 || die 'The data volume is missing.'
  compose run --rm --no-deps -T --entrypoint /bin/sh rokat-server -c \
    'p=/data/.rokat-maintenance; [ ! -L "$p" ] || exit 1; [ -f "$p" ] || (umask 077; set -C; : > "$p") || exit 1; sync -f "$p" && sync -f /data' ||
    die 'Could not close the application gate.'
}
open_application_gate() {
  check_service_health || die 'The services are not healthy. The application gate remains closed.'
  local database db_status db_current
  database=$(database_operation check) || die 'Could not verify the current database.'
  IFS=$'\t' read -r db_status db_current _ _ <<< "$database"
  [[ $db_status == current && $db_current == "$ROKAT_DATABASE_SCHEMA_VERSION" ]] ||
    die 'The release is incompatible with the database. The gate remains closed.'
  require_deployment_images
  compose run --rm --no-deps -T --entrypoint /bin/sh rokat-server -c \
    'rm -f -- /data/.rokat-maintenance && sync -f /data' || die 'Could not open the application gate.'
}
case "$operation" in
  recover-up|recover-open)
    (($# == 0)) || die 'Unexpected arguments.'
    [[ -s $config_dir.update/operation.json && -n $release_manifest && $bundle_mode == true ]] ||
      die 'Recovery requires an update journal and a matching signed release manifest.'
    printf '%s\n' 'Recovery requires a verified database and the selected matching release.'
    read -r -p 'Type RECOVER to continue: ' confirmation
    [[ $confirmation == RECOVER ]] || die 'Recovery cancelled.'
    configure
    require_deployment_images
    if [[ $operation == recover-up ]]; then
      recovery_binding authorize || die 'The selected release does not match the update journal.'
      # Stop any previously started server before creating the gate, before opening access.
      compose stop rokat-sfu rokat-server
      if [[ $database_provider == mariadb ]]; then
        compose up -d --no-deps mariadb
        wait_mariadb
      fi
      close_application_gate
      database=$(database_operation check)
      IFS=$'\t' read -r db_status db_current db_target _ <<< "$database"
      [[ $db_status == current && $db_current == "$ROKAT_DATABASE_SCHEMA_VERSION" && $db_target == "$db_current" ]] ||
        die 'The selected release cannot use the current database. The gate remains closed.'
      validate_turn_tls "$network_turn_host" "$network_turn_tls_port" "$config_dir/turn-tls/cert.pem" "$config_dir/turn-tls/key.pem"
      compose config --quiet
      if ! compose --startup-timeout 180s up -d --no-build --wait || ! check_service_health || ! check_running_release_images; then
        die 'Recovery services did not become healthy. The gate remains closed.'
      fi
      recovery_binding record || die 'Could not record the recovered release. The gate remains closed.'
      printf '%s\n' 'Services are healthy behind the gate. Inspect the installation before recover-open.'
    else
      recovery_binding verify || die 'Run recover-up for this exact release first. The gate remains closed.'
      check_running_release_images || die 'Running images do not match the recovered release. The gate remains closed.'
      check_service_health || die 'Services are not healthy. The gate remains closed.'
      database=$(database_operation check)
      IFS=$'\t' read -r db_status db_current db_target _ <<< "$database"
      [[ $db_status == current && $db_current == "$ROKAT_DATABASE_SCHEMA_VERSION" && $db_target == "$db_current" ]] ||
        die 'The database is incompatible with the selected release.'
      durable_copy "$release_manifest" "$config_dir.update/current-manifest.json"
      open_application_gate
      python3 "$script_dir/../scripts/release/update-journal.py" "$config_dir.update/operation.json" \
        finish recovered "$ROKAT_VERSION" "$ROKAT_DATABASE_SCHEMA_VERSION"
      printf '%s\n' 'Recovery completed and application access opened.'
    fi
    ;;
  verify-backup)
    (($# == 1)) || die 'Backup verification requires one archive.'
    archive=$(realpath -e -- "$1")
    [[ -f $archive && ! -L $archive ]] || die 'The backup must be a regular file.'
    gzip -t -- "$archive" || die 'The backup gzip stream is invalid.'
    valid_members "$archive" true || die 'The backup contains unsafe entries.'
    (
      set -e
      temporary=$(mktemp -d)
      trap 'rm -rf -- "$temporary"' EXIT
      tar -xOzf "$archive" backup-version > "$temporary/version"
      [[ $(cat "$temporary/version") == 3 ]] || die 'Unsupported backup version.'
      tar -xOzf "$archive" config/.env > "$temporary/environment"
      provider=$(managed_database_provider "$temporary/environment")
      if [[ $provider == mariadb ]]; then
        tar -xOzf "$archive" mariadb.sql > "$temporary/mariadb.sql"
        [[ -s $temporary/mariadb.sql ]] || die 'The MariaDB dump is empty.'
      fi
      tar -xOzf "$archive" data.tar > "$temporary/data.tar"
      valid_members "$temporary/data.tar" false || die 'The data archive contains unsafe entries.'
    )
    printf 'Backup structure verified: %s\n' "$archive"
    ;;
  restore-check)
    (($# == 0)) && [[ $project_override == true && $bundle_mode == true && -n $release_manifest ]] ||
      die 'Restore check requires an explicit isolated project and signed release.'
    configure
    [[ -f $config_dir/.rokat-restore-pending && ! -L $config_dir/.rokat-restore-pending &&
       $(cat "$config_dir/.rokat-restore-pending") == "$project_name" ]] ||
      die 'This project was not created by restore.'
    running_services=$(compose ps --services --filter status=running)
    ! grep -Fxq rokat-server <<< "$running_services" && ! grep -Fxq rokat-sfu <<< "$running_services" ||
      die 'The restored application must be stopped before checking the database.'
    close_application_gate
    if [[ $database_provider == mariadb ]]; then
      compose up -d --no-deps mariadb
      wait_mariadb
    fi
    database=$(database_operation check)
    IFS=$'\t' read -r db_status db_current db_target _ <<< "$database"
    [[ $db_status == current && $db_current == "$ROKAT_DATABASE_SCHEMA_VERSION" && $db_target == "$db_current" ]] ||
      die 'The restored database requires a matching release. The application gate remains closed.'
    printf '%s\n' 'Restored database matches the release. Application access remains closed.'
    ;;
  maintenance-stop|maintenance-open|maintenance-check)
    (($# == 0)) || die 'Unexpected arguments.'
    [[ $bundle_mode == true ]] || die 'Database maintenance requires a release bundle.'
    configure
    case "$operation" in
      maintenance-stop)
        close_application_gate
        # Release the published ports before switching between network owners.
        stop_services=(rokat-sfu rokat-server)
        compose stop "${stop_services[@]}"
        running_services=$(compose ps --services --filter status=running)
        for service in "${stop_services[@]}"; do
          ! grep -Fxq "$service" <<< "$running_services" || die "$service is still running."
        done
        ;;
      maintenance-open)
        open_application_gate
        if [[ $project_override == true && -f $config_dir/.rokat-restore-pending &&
              ! -L $config_dir/.rokat-restore-pending && $(cat "$config_dir/.rokat-restore-pending") == "$project_name" ]]; then
          rm -f -- "$config_dir/.rokat-restore-pending"
        fi
        ;;
      maintenance-check) database_operation check ;;
    esac
    ;;
  restore)
    (($# == 1)) || die 'Restore requires exactly one backup archive.'
    [[ $project_override == true ]] || die 'Restore requires an explicit new --project-name.'
    [[ $project_name =~ ^[a-z0-9][a-z0-9_-]*$ ]] || die 'Invalid Compose project name.'
    [[ ! -e $config_dir ]] || [[ -d $config_dir && -z $(ls -A -- "$config_dir") ]] || die 'Restore configuration directory must be empty.'
    if [[ -d $config_dir ]]; then restore_config_existed=true; fi
    python3 "$script_dir/compose-project.py" new "$project_name" || die 'Restore requires an empty project.'
    archive=$(realpath -- "$1")
    [[ -f $archive ]] || die 'Backup archive does not exist.'
    valid_members "$archive" true || die 'Unsafe backup archive entries.'
    while IFS= read -r member; do
      case "$member" in config|config/*|data.tar|mariadb.sql|backup-version) ;; *) die 'Unexpected backup archive entry.' ;; esac
    done < <(tar -tzf "$archive")
    staging=$(mktemp -d)
    trap finish_restore EXIT
    tar -xzf "$archive" --no-same-owner --no-same-permissions -C "$staging"
    [[ $(cat "$staging/backup-version") == 3 && -f $staging/config/.env ]] || die 'Unsupported or incomplete backup.'
    old_project=$(sed -n 's/^COMPOSE_PROJECT_NAME=//p' "$staging/config/.env")
    [[ $project_name != "$old_project" ]] || die 'Restore must use a distinct project name.'
    database_provider=$(managed_database_provider "$staging/config/.env")
    case "$database_provider" in
      sqlite) state_suffixes=(data) ;;
      mariadb) state_suffixes=(data mariadb-data) ;;
    esac
    for suffix in "${state_suffixes[@]}"; do
      ! docker volume inspect "$(state_volume "$suffix")" >/dev/null 2>&1 || die 'Restore target volumes already exist.'
      if [[ $suffix == data ]]; then
        [[ -f $staging/data.tar ]] || die 'Backup is missing data.tar.'
        valid_members "$staging/data.tar" false || die 'Unsafe persistent-state archive entries.'
      fi
    done
    [[ $database_provider != mariadb || -s $staging/mariadb.sql ]] || die 'MariaDB backup is missing its logical dump.'
    restore_config_owned=true
    mkdir -p -- "$config_dir"
    cp -a -- "$staging/config/." "$config_dir/"
    sed -i "s|^ROKAT_CONFIG_DIR=.*|ROKAT_CONFIG_DIR=$config_dir|;s|^COMPOSE_PROJECT_NAME=.*|COMPOSE_PROJECT_NAME=$project_name|" "$config_dir/.env"
    if [[ $database_provider == mariadb ]]; then
      old_config=$(sed -n 's/^ROKAT_CONFIG_DIR=//p' "$staging/config/.env")
      [[ -n $old_config ]] || die 'MariaDB backup is missing its configuration root.'
      for key in MARIADB_ROOT_PASSWORD_FILE MARIADB_PASSWORD_FILE; do
        source=$(value "$key")
        [[ $source == "$old_config/"* ]] || die 'MariaDB backup must contain both secret files inside its configuration.'
        relocated=$(realpath -m -- "$config_dir/${source#"$old_config"/}")
        [[ $relocated == "$config_dir/"* && -f $relocated ]] || die 'MariaDB secret file is missing from the backup.'
        set_env_value "$config_dir/.env" "$key" "$relocated"
        chmod 600 "$relocated"
        if [[ $key == MARIADB_PASSWORD_FILE ]]; then chown 1654:1654 "$relocated"; else chown 0:0 "$relocated"; fi
      done
    fi
    chmod 700 "$config_dir"
    chmod 600 "$config_dir/.env"
    configure
    compose config --quiet
    for suffix in "${state_suffixes[@]}"; do
      case "$suffix" in
        data) volume_restore "$(state_volume "$suffix")" "$suffix.tar" 1654:1654 ;;
        mariadb-data)
          create_state_volume mariadb-data mariadb-data
          restored_volumes+=("$(state_volume "$suffix")")
          ;;
      esac
    done
    if [[ $database_provider == mariadb ]]; then
      restore_database_started=true
      compose up -d --no-deps mariadb
      wait_mariadb
      compose exec -T mariadb /bin/bash /usr/local/bin/rokat-mariadb-maintenance.sh restore < "$staging/mariadb.sql"
      compose stop mariadb
    fi
    printf '%s\n' "$project_name" > "$config_dir/.rokat-restore-pending"
    durable_sync "$config_dir/.rokat-restore-pending"
    printf '%s\n' 'Restored into an isolated, stopped project. Review bind IPs and client server URL before up; original state was preserved.'
    ;;
  up|down|status|validate|show-setup-password|show-invite)
    (($# == 0)) || die 'Unexpected arguments.'
    configure
    case "$operation" in
      up)
        require_deployment_images
        validate_turn_tls "$network_turn_host" "$network_turn_tls_port" "$config_dir/turn-tls/cert.pem" "$config_dir/turn-tls/key.pem"
        compose config --quiet
        prepare_local_udp_receive_limit
        if [[ -f $config_dir/.rokat-new ]]; then
          # Create the persistent volumes once. Later starts must never replace a missing one.
          create_state_volume rokat-data data
          if [[ $database_provider == mariadb ]]; then create_state_volume mariadb-data mariadb-data; fi
          rm -- "$config_dir/.rokat-new"
        fi
        # Bound the whole Compose startup, including waits for service dependencies.
        if ! compose --startup-timeout 180s up -d --no-build --wait || ! check_service_health; then
          compose ps --all >&2 || true
          die 'The deployment did not start or reach readiness. Inspect the service status and logs.'
        fi
        warn_low_udp_receive_limit
        ;;
      down) compose down ;;
      status) compose ps ;;
      validate)
        validate_turn_tls "$network_turn_host" "$network_turn_tls_port" "$config_dir/turn-tls/cert.pem" "$config_dir/turn-tls/key.pem"
        compose config --quiet
        ;;
      show-setup-password)
        compose exec -T --user 1654:1654 rokat-server /bin/sh -c \
          'test -s /data/secrets/setup-password || { printf "%s\n" "The setup password is no longer available after setup." >&2; exit 1; }; cat /data/secrets/setup-password'
        ;;
      show-invite)
        python3 "$script_dir/public-address.py" invite "$network_public_url" ||
          die 'Could not format the public Rokat invitation.'
        ;;
    esac
    ;;
  rotate-token-key|assign-creator)
    maintenance_arguments=("--$operation")
    if [[ $operation == assign-creator ]]; then
      (($# == 1)) || die 'Creator recovery requires exactly one existing profile ID.'
      [[ $1 =~ ^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$ ]] || die 'Invalid profile ID.'
      maintenance_arguments+=("$1")
    else
      (($# == 0)) || die 'Unexpected arguments.'
    fi
    configure
    require_deployment_images
    trap restart_previous EXIT
    services=$(compose ps --services --filter status=running)
    for service in rokat-sfu rokat-server; do
      if grep -Fxq "$service" <<< "$services"; then running+=("$service"); fi
    done
    if ((${#running[@]})); then compose stop "${running[@]}"; fi
    if [[ $database_provider == mariadb ]]; then
      if ! grep -Fxq mariadb <<< "$services"; then database_temporary=true; fi
      compose up -d --no-deps mariadb
      wait_mariadb
    fi
    compose run --rm --no-deps rokat-server --compose "${maintenance_arguments[@]}"
    ;;
  space-check)
    (($# == 1)) || die 'Space check requires the backup destination.'
    configure
    destination=$(realpath -m -- "$1")
    [[ -d $(dirname -- "$destination") ]] || die 'Backup destination parent must exist.'
    require_deployment_images
    docker volume inspect "${project_name}_rokat-data" >/dev/null 2>&1 || die 'The data volume is missing.'
    # Writers are still live. Count apparent sizes and allow for tar headers and padding
    # without reading a moving SQLite WAL or failing when a transient upload disappears.
    data_bytes=$(docker run --rm --platform linux/amd64 --user 0:0 --entrypoint find \
      -v "${project_name}_rokat-data:/source:ro" "$helper_image" /source -ignore_readdir_race -printf '%s\n' |
      awk '/^[0-9]+$/ {total += $1 + 2048; next} {exit 1} END {if (!NR) exit 1; printf "%.0f\n", total + 10240}') ||
      die 'Could not estimate the data archive size.'
    config_bytes=$(tar -chf - -C "$config_dir" . | wc -c) || die 'Could not estimate configuration size.'
    sql_bytes=0
    if [[ $database_provider == mariadb ]]; then
      for key in MARIADB_ROOT_PASSWORD_FILE MARIADB_PASSWORD_FILE; do
        source=$(value "$key")
        [[ -f $source ]] || die 'MariaDB backup requires both readable secret files.'
        config_bytes=$((config_bytes + $(stat -c %s -- "$source") + 1024))
      done
      sql_bytes=$(compose exec -T mariadb /bin/bash /usr/local/bin/rokat-mariadb-maintenance.sh dump | wc -c) ||
        die 'Could not estimate the MariaDB dump size.'
      ((sql_bytes > 0)) || die 'The MariaDB dump was empty.'
    fi
    staging_bytes=$((data_bytes + config_bytes + sql_bytes + 10240))
    archive_bytes=$((staging_bytes + (staging_bytes + 999) / 1000 + 1048576))
    python3 "$script_dir/../scripts/release/check-backup-space.py" "${TMPDIR:-/tmp}" "$(dirname -- "$destination")" \
      "$staging_bytes" "$archive_bytes" || die 'Insufficient space for a consistent backup.'
    ;;
  backup)
    (($# == 1)) || die 'Backup requires exactly one destination archive.'
    configure
    destination=$(realpath -m -- "$1")
    [[ $destination != "$config_dir" && $destination != "$config_dir/"* ]] || die 'Backup destination must be outside the configuration directory.'
    [[ ! -e $destination ]] || die 'Backup destination already exists.'
    [[ -d $(dirname -- "$destination") ]] || die 'Backup destination parent must exist.'
    for suffix in "${state_suffixes[@]}"; do
      docker volume inspect "$(state_volume "$suffix")" >/dev/null 2>&1 || die 'Start this project once before backup.'
    done
    require_deployment_images
    staging=$(mktemp -d)
    stop_writers
    cp -aL -- "$config_dir" "$staging/config"
    if [[ $database_provider == mariadb ]]; then
      mkdir -p -- "$staging/config/secrets"
      for key in MARIADB_ROOT_PASSWORD_FILE MARIADB_PASSWORD_FILE; do
        source=$(value "$key")
        [[ -f $source ]] || die 'MariaDB backup requires both readable secret files.'
        case "$key" in
          MARIADB_ROOT_PASSWORD_FILE) secret_name=mariadb-root-password ;;
          MARIADB_PASSWORD_FILE) secret_name=mariadb-password ;;
        esac
        cp -- "$source" "$staging/config/secrets/$secret_name"
        chmod 600 "$staging/config/secrets/$secret_name"
        set_env_value "$staging/config/.env" "$key" "$config_dir/secrets/$secret_name"
      done
    fi
    printf '%s\n' 3 > "$staging/backup-version"
    volume_archive "${project_name}_rokat-data" data.tar
    archive_members=(config backup-version data.tar)
    if [[ $database_provider == mariadb ]]; then
      # Keep application writers stopped while dumping the matching database snapshot.
      if [[ ! " ${running[*]} " == *' mariadb '* ]]; then database_temporary=true; fi
      compose up -d --no-deps mariadb
      wait_mariadb
      compose exec -T mariadb /bin/bash /usr/local/bin/rokat-mariadb-maintenance.sh dump > "$staging/mariadb.sql"
      [[ -s $staging/mariadb.sql ]] || die 'MariaDB dump was empty.'
      archive_members+=(mariadb.sql)
    fi
    backup_partial=$(mktemp -- "$(dirname -- "$destination")/.rokat-backup.XXXXXXXX")
    tar -czf "$backup_partial" -C "$staging" "${archive_members[@]}"
    mv -nT -- "$backup_partial" "$destination"
    [[ ! -e $backup_partial ]] || die 'Backup destination already exists.'
    backup_partial=
    durable_sync "$destination"
    printf 'Backup created: %s. It contains credentials and must remain private.\n' "$destination"
    ;;
  *) usage; die 'Unknown operation.' ;;
esac
