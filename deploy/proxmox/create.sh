#!/usr/bin/env bash
# Create a small unprivileged Proxmox LXC and install the native Rokat bundle.
set -euo pipefail
umask 077
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
source "$script_dir/../prod/network.sh"

die() { printf '%s\n' "$*" >&2; exit 1; }
usage() {
  cat <<'EOF'
Run as root on a Proxmox VE amd64 node with this repository checkout:
  bash deploy/proxmox/create.sh --bundle /root/rokat-native.tar.gz \
    --public-url http://PUBLIC_IPV4:5080

Noise:  --bundle FILE (with FILE.sha256), --public-url http://PUBLIC_IPV4:5080
Caddy:  --bundle FILE --public-url https://DOMAIN --node-ip PUBLIC_IPV4 --trusted-proxy PEER_IP
Options:
  --ctid ID                  Free container ID (default: next cluster ID)
  --storage NAME             Root disk storage (default: local-lvm)
  --template-storage NAME    Template storage (default: local)
  --template NAME            Official debian-13-standard_*_amd64 template
  --bridge NAME              Bridge (default: vmbr0)
  --ip dhcp|IPV4/PREFIX      Container interface address, including a LAN address
  --gateway IPV4            Optional default gateway for a static interface
  --nameserver IPV4          DNS resolver (default: Proxmox node setting)
  --vlan ID                  Optional VLAN tag
  --hostname NAME            Container name (default: rokat)
  --cores N                  CPU limit (default: 2)
  --memory MiB               RAM limit (default: 1024)
  --swap MiB                 Additional host swap allowance (default: 512)
  --disk GiB                 Root disk including files (default: 4)
  --trusted-proxy IP         Exact TLS-terminating proxy address as seen by Rokat
  --turn-udp-port PORT        TURN/STUN UDP listener (default: 3478)
  --turn-tls-port PORT       Optional TURN TCP/TLS listener (requires DNS and certificates)
  --turn-host HOST           Optional DNS name for TURN/TLS certificate validation
  --turn-tls-cert FILE       Certificate chain for TURN TLS
  --turn-tls-key FILE        Private key for TURN TLS
  --turn-relay-port-range FIRST-LAST  Advanced UDP relay range (default: 30000-30049)
  --turn-local-route BOOL     Route local TURN relay packets inside the LXC (default: true)

The container has no Docker, SDK, Go, Redis, nesting or keyctl features.
Host CPU instructions are available directly; no virtual CPU model is needed.
Swap uses the Proxmox node's swap; no swap file is created inside the container.
Existing containers are never reused. Failed installs are retained for diagnosis.
For WAN access, forward the Rokat TCP port, media UDP 7882, TURN listeners and the UDP relay range.
EOF
}
bundle= public_url= node_ip= turn_host= turn_tls_cert= turn_tls_key= trusted_proxy=
ctid= template= gateway= nameserver= vlan=
storage=local-lvm template_storage=local bridge=vmbr0 ip=dhcp hostname=rokat
cores=2 memory=1024 swap=512 disk=4
turn_udp_port=3478 turn_tls_port=0 turn_relay_port_range=30000-30049
turn_local_route=true
while (($#)); do
  case "$1" in
    --help|-h) usage; exit 0 ;;
    --bundle|--public-url|--node-ip|--turn-host|--turn-udp-port|--turn-tls-port|--turn-tls-cert|--turn-tls-key|--turn-relay-port-range|--turn-local-route|--ctid|--storage|--template-storage|--template|--bridge|--ip|--gateway|--nameserver|--vlan|--hostname|--cores|--memory|--swap|--disk|--trusted-proxy)
      (($# >= 2)) || die "Missing value for $1."
      option=${1#--}; option=${option//-/_}
      printf -v "$option" '%s' "$2"
      shift 2 ;;
    *) die "Unknown option: $1" ;;
  esac
done
[[ -n $bundle && -n $public_url ]] || { usage >&2; die 'Missing required arguments: --bundle and --public-url.'; }
printf '%s\n' '[1/16] Checking network settings, storage and release checksum'
public_url=${public_url,,}
origin_host=$(python3 - "$public_url" <<'PY'
import sys
from urllib.parse import urlsplit
try:
    print(urlsplit(sys.argv[1]).hostname or "")
except ValueError:
    print("")
PY
) || die 'Could not read the public server address.'
if [[ $public_url == http://* ]]; then
  [[ -z $node_ip || $node_ip == "$origin_host" ]] || die 'For Noise, use the same public IPv4 in the server address and media address.'
  node_ip=$origin_host
  ipv4 "$node_ip" || die 'Noise requires the public IPv4 directly in --public-url.'
  [[ $public_url == "http://$node_ip:5080" ]] || die 'Noise uses the public address http://PUBLIC_IPV4:5080.'
  [[ -z $trusted_proxy ]] || die 'Noise does not use a trusted proxy.'
elif [[ $public_url == https://* ]]; then
  [[ -n $node_ip ]] || die 'Caddy requires --node-ip for public SFU and TURN traffic.'
  [[ $origin_host =~ [A-Za-z] ]] || die 'Caddy requires a public domain in --public-url.'
  client_ipv4 "$node_ip" || die 'Caddy requires a public IPv4 in --node-ip for SFU and TURN.'
  [[ -n $trusted_proxy ]] || die 'Caddy requires --trusted-proxy with its exact peer IP as seen by the LXC.'
else
  die 'Use http://PUBLIC_IPV4:5080 for Noise or https://DOMAIN for Caddy.'
fi
validate_network "$public_url" "$node_ip"
if [[ -n $trusted_proxy ]]; then
  validate_transport_deployment "$public_url" "$trusted_proxy"
else
  validate_transport_deployment "$public_url"
fi
turn_host=${turn_host:-$node_ip}
validate_ice_host "$turn_host" || die 'Invalid public TURN host.'
validate_turn_ports "$turn_udp_port" "$turn_tls_port" "$turn_relay_port_range"
validate_turn_local_route "$turn_local_route"
validate_turn_tls "$turn_host" "$turn_tls_port" "$turn_tls_cert" "$turn_tls_key"
((turn_udp_port >= 1024 && (turn_tls_port == 0 || turn_tls_port >= 1024))) || die 'Use TURN listener ports above 1023 in the LXC.'
[[ $turn_udp_port != 7882 ]] || die 'The TURN UDP port conflicts with the SFU media port.'
[[ $turn_tls_port == 0 || $turn_tls_port != 5080 ]] || die 'The TURN TLS port conflicts with the Rokat TCP listener.'
[[ -f $bundle && -f $bundle.sha256 ]] || die 'Provide the native archive and its .sha256 companion.'
((EUID == 0)) || die 'Run this script as root on the Proxmox node.'
[[ $(uname -m) == x86_64 ]] || die 'Only amd64 Proxmox nodes are supported.'
for command in pct pvesh pveam pvesm sha256sum tar flock sysctl; do
  command -v "$command" >/dev/null || die "Required command is missing: $command"
done
[[ -f $script_dir/install-container.sh ]] || die 'Keep install-container.sh beside create.sh.'
[[ -f $script_dir/setup-host-network.sh ]] || die 'Keep setup-host-network.sh beside create.sh.'
[[ -f $script_dir/rokat-turn-local-route.service && -f $script_dir/../prod/configure-turn-local-route.sh ]] ||
  die 'Keep the local TURN route service and script in the deployment checkout.'
bundle=$(realpath -- "$bundle")
read -r expected_hash _ < "$bundle.sha256"
[[ $expected_hash =~ ^[a-fA-F0-9]{64}$ ]] || die 'Invalid bundle checksum file.'
actual_hash=$(sha256sum -- "$bundle"); actual_hash=${actual_hash%% *}
[[ ${expected_hash,,} == "$actual_hash" ]] || die 'Bundle SHA256 mismatch.'
for name in "$storage" "$template_storage" "$bridge" "$hostname"; do
  [[ $name =~ ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,62}$ ]] || die 'Invalid storage, bridge or hostname.'
done
positive() { [[ $1 =~ ^[1-9][0-9]{0,5}$ ]]; }
for value in "$cores" "$memory" "$disk"; do positive "$value" || die 'CPU, memory and disk must be positive integers.'; done
[[ $swap =~ ^(0|[1-9][0-9]{0,5})$ ]] || die 'Swap must be a nonnegative integer.'
((memory >= 512 && disk >= 2)) || die 'Use at least 512 MiB RAM and a 2 GiB disk.'
if [[ $ip != dhcp ]]; then
  [[ $ip =~ ^([^/]+)/([0-9]{1,2})$ ]] || die 'Use --ip dhcp or an IPv4 CIDR.'
  address=${BASH_REMATCH[1]}; prefix=${BASH_REMATCH[2]}
  ipv4 "$address" && ((10#$prefix >= 1 && 10#$prefix <= 32)) || die 'Invalid container IPv4 CIDR.'
else
  [[ -z $gateway ]] || die '--gateway requires a static --ip.'
fi
[[ -z $gateway ]] || ipv4 "$gateway" || die 'Invalid gateway IPv4.'
[[ -z $nameserver ]] || ipv4 "$nameserver" || die 'Invalid DNS IPv4.'
[[ -z $vlan ]] || { positive "$vlan" && ((vlan <= 4094)); } || die 'VLAN must be between 1 and 4094.'
[[ -d /sys/class/net/$bridge ]] || die 'The network bridge does not exist.'
[[ -z $ctid || $ctid =~ ^[1-9][0-9]{2,8}$ ]] || die 'Invalid container ID.'

# Serialize this installer's ID allocation; pct also enforces cluster-wide ID ownership.
exec 9>/run/lock/rokat-proxmox-create.lock
flock -n 9 || die 'Another Rokat container installation is running on this node.'
ctid=${ctid:-$(pvesh get /cluster/nextid)}
[[ $ctid =~ ^[1-9][0-9]{2,8}$ ]] || die 'Proxmox did not return a valid container ID.'
[[ ! -e /etc/pve/lxc/$ctid.conf && ! -e /etc/pve/qemu-server/$ctid.conf ]] || die 'The requested ID is already in use.'
pvesh get /cluster/nextid --vmid "$ctid" >/dev/null
pvesm list "$storage" --content rootdir >/dev/null
pvesm list "$template_storage" --content vztmpl >/dev/null

printf '%s\n' '[2/16] Preparing the Debian 13 container template'
if [[ -z $template ]]; then
  pveam update
  template=$(pveam available --section system | awk '$2 ~ /^debian-13-standard_.*_amd64\.tar\.(zst|xz|gz)$/ {print $2}' | sort -V | tail -n 1)
fi
[[ $template =~ ^debian-13-standard_[a-zA-Z0-9.+_-]+_amd64\.tar\.(zst|xz|gz)$ ]] || die 'No official Debian 13 amd64 standard template selected.'
template_volume="$template_storage:vztmpl/$template"
if ! pvesm path "$template_volume" >/dev/null 2>&1 || [[ ! -f $(pvesm path "$template_volume") ]]; then
  pveam download "$template_storage" "$template"
fi

# An inet6 manual stanza alongside IPv4 DHCP can make ifupdown2 wait for DHCPv6.
network="name=eth0,bridge=$bridge,ip=$ip,firewall=1"
[[ -z $gateway ]] || network+=",gw=$gateway"
[[ -z $vlan ]] || network+=",tag=$vlan"
arguments=(--arch amd64 --ostype debian --unprivileged 1 --hostname "$hostname"
  --cores "$cores" --memory "$memory" --swap "$swap" --rootfs "$storage:$disk"
  --net0 "$network" --onboot 1 --description 'Rokat native: Debian 13, SQLite, SFU; no Docker')
[[ -z $nameserver ]] || arguments+=(--nameserver "$nameserver")
printf '[3/16] Creating unprivileged container %s\n' "$ctid"
created=false
finish() {
  result=$?
  if [[ $created == true && $result != 0 ]]; then
    printf 'Installation failed. Container %s was retained; inspect it with pct enter %s.\n' "$ctid" "$ctid" >&2
  fi
  exit "$result"
}
trap finish EXIT
# pct's unprivileged template extractor must traverse its host-side directories.
# A private umask would make those directories inaccessible to the mapped UID.
(umask 022; pct create "$ctid" "$template_volume" "${arguments[@]}")
created=true
printf '[4/16] Starting Debian in container %s\n' "$ctid"
pct start "$ctid"
ready=false
for ((attempt=0; attempt<60; attempt++)); do
  if pct exec "$ctid" -- test -f /etc/os-release 2>/dev/null; then ready=true; break; fi
  sleep 1
done
[[ $ready == true ]] || die 'The new container did not start.'
printf '%s\n' '[5/16] Copying Rokat Server and SFU to the container'
pct exec "$ctid" -- install -d -m 700 /root/rokat-install
pct push "$ctid" "$bundle" /root/rokat-install/bundle.tar.gz --perms 600
pct push "$ctid" "$script_dir/install-container.sh" /root/rokat-install/install-container.sh --perms 700
pct push "$ctid" "$script_dir/../prod/network.sh" /root/rokat-network.sh --perms 600
pct push "$ctid" "$script_dir/../prod/public-address.py" /root/public-address.py --perms 600
pct push "$ctid" "$script_dir/../prod/configure-turn-local-route.sh" /root/rokat-install/configure-turn-local-route.sh --perms 600
pct push "$ctid" "$script_dir/rokat-turn-local-route.service" /root/rokat-install/rokat-turn-local-route.service --perms 600
printf '%s\n' '[6/16] Verifying the copied archive and checking its contents'
pct exec "$ctid" -- bash -c 'printf "%s  %s\n" "$1" /root/rokat-install/bundle.tar.gz | sha256sum --check --status' bash "$actual_hash"
tls_arguments=()
proxy_arguments=()
if [[ -n $trusted_proxy ]]; then proxy_arguments=(--trusted-proxy "$trusted_proxy"); fi
if [[ $turn_tls_port != 0 ]]; then
  pct push "$ctid" "$(realpath -- "$turn_tls_cert")" /root/rokat-install/turn-cert.pem --perms 600
  pct push "$ctid" "$(realpath -- "$turn_tls_key")" /root/rokat-install/turn-key.pem --perms 600
  tls_arguments=(--turn-tls-port "$turn_tls_port" --turn-tls-cert /root/rokat-install/turn-cert.pem
    --turn-tls-key /root/rokat-install/turn-key.pem --turn-host "$turn_host")
fi
# The installer is noninteractive. Keep the wizard's terminal out of APT's progress output.
pct exec "$ctid" -- bash /root/rokat-install/install-container.sh \
  --bundle /root/rokat-install/bundle.tar.gz --public-url "$public_url" \
  --node-ip "$node_ip" --turn-udp-port "$turn_udp_port" \
  --turn-relay-port-range "$turn_relay_port_range" \
  --turn-local-route "$turn_local_route" "${tls_arguments[@]}" "${proxy_arguments[@]}" </dev/null

# Network socket buffers are host limits. Preserve larger current/persistent values.
printf '%s\n' '[15/16] Applying UDP buffer settings and restarting both services'
bash "$script_dir/setup-host-network.sh"
pct exec "$ctid" -- bash /root/rokat-install/install-container.sh --restart-services
printf '%s\n' '[16/16] Checking Rokat Server and SFU health after restart'
pct exec "$ctid" -- bash /root/rokat-install/install-container.sh --check-ready
pct exec "$ctid" -- rm -rf -- /root/rokat-install
printf '\nRokat installed in unprivileged CT %s (%s MiB RAM, %s MiB swap, %s cores, %s GiB disk).\n' "$ctid" "$memory" "$swap" "$cores" "$disk"
if [[ $public_url == https://* ]]; then
  printf 'Caddy endpoint: %s; allow HTTPS on the proxy, and allow UDP 7882, %s and %s on this server.\n' \
    "$public_url" "$turn_udp_port" "$turn_relay_port_range"
else
  printf 'Noise endpoint: %s; allow TCP 5080 and UDP 7882, %s and %s from intended clients.\n' \
    "$public_url" "$turn_udp_port" "$turn_relay_port_range"
fi
printf 'Rokat invitation: '
python3 "$script_dir/../prod/public-address.py" invite "$public_url"
if [[ $turn_tls_port != 0 ]]; then printf 'Allow TURN TLS on TCP %s.\n' "$turn_tls_port"; fi
printf 'Read the initial password privately: pct exec %s -- cat /var/lib/rokat/secrets/setup-password\n' "$ctid"
printf 'Logs: pct exec %s -- journalctl -u rokat-server -u rokat-sfu -n 80\n' "$ctid"
