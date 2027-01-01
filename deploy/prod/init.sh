#!/usr/bin/env bash
# Initialize a production deployment without replacing existing credentials.
set -euo pipefail
umask 077
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
config_dir="$script_dir/config"
public_url= bind_ip= http_bind_ip= node_ip= stun_host= stun_port= turn_host=
from_compose=false
trusted_proxies=()
turn_local_route=false turn_udp_port=3478 turn_relay_port_range=30000-30049
server_port=5080
project_name=rokat
image=
sfu_image=
bundle_mode=false
database_provider=sqlite
die() { printf '%s\n' "$*" >&2; exit 1; }
source "$script_dir/network.sh"
source "$script_dir/release.sh"
if load_release_manifest; then
  bundle_mode=true
  image=$ROKAT_SERVER_IMAGE
  sfu_image=$ROKAT_SFU_IMAGE
else
  sfu_image=$(sed -n 's/^[[:space:]]*"image":[[:space:]]*"\([^"]*\)".*/\1/p' "$script_dir/sfu-source.json")
  [[ $sfu_image =~ ^[A-Za-z0-9][A-Za-z0-9._/:@-]*$ ]] || die 'Invalid local SFU image in sfu-source.json.'
fi
usage() {
  printf '%s\n' \
    'init.sh --config-dir DIR [--project-name NAME] --from-compose' \
    'init.sh --config-dir DIR --public-url http://IPv4:5080' \
    '     or --public-url https://DOMAIN --node-ip PUBLIC_IPV4 --trusted-proxy IP' \
    '        [--bind-ip IPv4] [--http-bind-ip IPv4]' \
    '        [--server-port PORT] [--database-provider sqlite|mariadb] [--image IMAGE]' \
    '        [--stun-host HOST] [--stun-port PORT] [--turn-udp-port PORT]' \
    '        [--turn-relay-port-range FIRST-LAST] [--turn-local-route true|false] [--project-name NAME]' \
    'Use --from-compose alone with a matching bundle to service a running standard SQLite project.'
}
while (($#)); do
  case "$1" in
    --help) usage; exit 0 ;;
    --from-compose) from_compose=true; shift ;;
    --config-dir|--public-url|--server-port|--bind-ip|--http-bind-ip|--trusted-proxy|--node-ip|--stun-host|--stun-port|--turn-host|--turn-udp-port|--turn-relay-port-range|--turn-local-route|--project-name|--image|--database-provider)
      (($# >= 2)) || die "Missing value for $1."
      case "$1" in
        --config-dir) config_dir=$2 ;;
        --public-url) public_url=$2 ;; --server-port) server_port=$2 ;;
        --bind-ip) bind_ip=$2 ;; --node-ip) node_ip=$2 ;;
        --http-bind-ip) http_bind_ip=$2 ;;
        --trusted-proxy) trusted_proxies+=("$2") ;;
        --stun-host) stun_host=$2 ;; --stun-port) stun_port=$2 ;;
        --turn-host) turn_host=$2 ;; --turn-udp-port) turn_udp_port=$2 ;;
        --turn-relay-port-range) turn_relay_port_range=$2 ;;
        --turn-local-route) turn_local_route=$2 ;;
        --project-name) project_name=$2 ;; --image) image=$2 ;;
        --database-provider) database_provider=${2,,} ;;
      esac
      shift 2 ;;
    *) die "Unknown option $1." ;;
  esac
done
if [[ $from_compose == true ]]; then
  [[ $bundle_mode == true && $image == "$ROKAT_SERVER_IMAGE" ]] || die 'Use the matching verified release bundle.'
  [[ -z $public_url$bind_ip$http_bind_ip$node_ip$stun_host$stun_port$turn_host && ${#trusted_proxies[@]} == 0 &&
     $database_provider == sqlite && $turn_local_route == false && $turn_udp_port == 3478 &&
     $turn_relay_port_range == 30000-30049 && $server_port == 5080 ]] ||
    die 'Use only --config-dir and --project-name with --from-compose.'
  resolve_release_image_ids
  verify_release_images
  selection=$(python3 "$script_dir/compose-project.py" inspect "$project_name" "$ROKAT_SERVER_IMAGE_ID" "$ROKAT_SFU_IMAGE_ID") ||
    die 'Cannot identify the running SQLite installation. No configuration was created.'
  mapfile -t inputs <<< "$selection"
  public_url=${inputs[0]}
  node_ip=${inputs[1]}
  if [[ -n ${inputs[2]:-} ]]; then trusted_proxies+=("${inputs[2]}"); fi
  http_bind_ip=${inputs[3]:-}
fi
public_url=${public_url,,}
bind_ip=${bind_ip:-0.0.0.0}
if [[ $public_url == http://* ]]; then
  host=${public_url#http://}
  host=${host%/}
  node_ip=${node_ip:-${host%%:*}}
  http_bind_ip=${http_bind_ip:-$bind_ip}
else
  http_bind_ip=${http_bind_ip:-127.0.0.1}
fi
turn_host=${turn_host:-$node_ip}
[[ -n $image ]] || die 'Pass --image when initializing from the deployment source checkout.'
if [[ $bundle_mode == true ]]; then
  [[ $image == "$ROKAT_SERVER_IMAGE" ]] || die 'A release bundle uses its pinned server image. Remove --image.'
fi
command -v openssl >/dev/null || die 'OpenSSL is required.'
command -v flock >/dev/null || die 'flock is required.'
[[ $database_provider == sqlite || $database_provider == mariadb ]] || die 'Use sqlite or mariadb as the database provider.'
[[ $database_provider != mariadb || $EUID == 0 ]] || die 'MariaDB initialization requires root to assign the private application secret to uid 1654.'
[[ $project_name =~ ^[a-z0-9][a-z0-9_-]*$ ]] || die 'Use a lowercase Compose project name.'
[[ $image =~ ^[A-Za-z0-9._/@:-]+$ ]] || die 'Invalid image name.'
port "$server_port" || die 'Ports must be between 1 and 65535.'
{ [[ $bind_ip == 0.0.0.0 ]] || ipv4 "$bind_ip"; } ||
  die 'Use a non-loopback IPv4 bind address.'
[[ $public_url == http://* && $http_bind_ip == 0.0.0.0 ]] || validate_http_bind_ip "$http_bind_ip" || die 'Use 127.0.0.1 or a concrete local IPv4 address for --http-bind-ip.'
validate_transport_deployment "$public_url" "${trusted_proxies[@]}"
validate_network "$public_url" "$node_ip"
validate_ice_host "$turn_host" || die 'Use --turn-host with a client-reachable DNS name or non-reserved IPv4 address.'
[[ -z $stun_host ]] || validate_ice_host "$stun_host" || die 'Use --stun-host with a client-reachable DNS name or non-reserved IPv4 address.'
[[ -z $stun_port ]] || port "$stun_port" || die 'Invalid STUN port.'
validate_turn_ports "$turn_udp_port" 0 "$turn_relay_port_range"
validate_turn_local_route "$turn_local_route"
config_dir=$(realpath -m -- "$config_dir")
[[ $config_dir =~ ^/[A-Za-z0-9_./-]+$ ]] || die 'Use an absolute configuration path containing only letters, numbers, dot, slash, underscore and hyphen.'
mkdir -p -- "$(dirname -- "$config_dir")"
exec 9> "$config_dir.lock"
flock -n 9 || die 'Another operation owns this configuration; try again after it finishes.'
if [[ -e $config_dir/.env ]]; then
  [[ $from_compose == false ]] || die 'Use an empty configuration directory for --from-compose.'
  printf '%s\n' 'Configuration already exists; existing settings and secrets were preserved.'
  exit 0
fi
[[ ! -e $config_dir ]] || [[ -d $config_dir && -z $(ls -A -- "$config_dir") ]] || die 'Configuration directory must be empty.'
if [[ $from_compose == false && $bundle_mode == true ]]; then
  python3 "$script_dir/compose-project.py" new "$project_name" || die 'Use an empty project or inspect the existing installation first.'
fi
staging=$(mktemp -d "$(dirname -- "$config_dir")/.rokat-init.XXXXXX")
trap 'rm -rf -- "$staging"' EXIT
cat > "$staging/.env" <<EOF
COMPOSE_PROJECT_NAME=$project_name
ROKAT_CONFIG_DIR=$config_dir
ROKAT_DATABASE_PROVIDER=$database_provider
ROKAT_PUBLIC_SERVER_URL=$public_url
ROKAT_SERVER_PORT=$server_port
ROKAT_TURN_UDP_PORT=$turn_udp_port
ROKAT_TURN_TLS_PORT=0
ROKAT_TURN_RELAY_PORT_RANGE=$turn_relay_port_range
ROKAT_TURN_LOCAL_ROUTE=$turn_local_route
ROKAT_TURN_HOST=$turn_host
ROKAT_BIND_IP=$http_bind_ip
BIND_IP=$bind_ip
NODE_IP=$node_ip
EOF
if ((${#trusted_proxies[@]})); then printf 'ROKAT_TRUSTED_PROXY_IP=%s\n' "${trusted_proxies[0]}" >> "$staging/.env"; fi
if [[ $bundle_mode == false ]]; then
  printf 'ROKAT_IMAGE=%s\nROKAT_SFU_IMAGE=%s\n' "$image" "$sfu_image" >> "$staging/.env"
fi
if [[ -n $stun_host ]]; then printf 'ROKAT_STUN_HOST=%s\n' "$stun_host" >> "$staging/.env"; fi
if [[ -n $stun_port ]]; then printf 'ROKAT_STUN_PORT=%s\n' "$stun_port" >> "$staging/.env"; fi
if [[ $database_provider == mariadb ]]; then
  mkdir -m 700 -- "$staging/secrets"
  openssl rand -hex 36 > "$staging/secrets/mariadb-root-password"
  openssl rand -hex 36 > "$staging/secrets/mariadb-password"
  chmod 600 "$staging/secrets/"*
  chown 1654:1654 "$staging/secrets/mariadb-password"
  cat >> "$staging/.env" <<EOF
MARIADB_DATABASE=rokat
MARIADB_USER=rokat
MARIADB_ROOT_PASSWORD_FILE=$config_dir/secrets/mariadb-root-password
MARIADB_PASSWORD_FILE=$config_dir/secrets/mariadb-password
EOF
fi
if [[ $from_compose == false && $bundle_mode == true ]]; then
  printf '%s\n' "$project_name" > "$staging/.rokat-new"
fi
load_network "$staging"
chmod 600 "$staging/.env"
if [[ -d $config_dir ]]; then rmdir -- "$config_dir"; fi
mv -- "$staging" "$config_dir"
trap - EXIT
printf 'Initialized private configuration in %s.\n' "$config_dir"
printf 'Initial setup sends one anonymous installation event to https://rokat.net, even when catalog publication is disabled.\n'
