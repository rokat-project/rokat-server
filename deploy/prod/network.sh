#!/usr/bin/env bash
# Validate deployment addresses and render instance-specific SFU settings.
network_helper_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
public_address() {
  command -v python3 >/dev/null || die 'Python 3 is required to validate public addresses.'
  python3 "$network_helper_dir/public-address.py" "$1" "$2"
}
port() { [[ $1 =~ ^[1-9][0-9]{0,4}$ ]] && ((10#$1 <= 65535)); }
ipv4_literal() {
  local address=$1 octet
  local -a octets
  [[ $address =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] || return 1
  IFS=. read -r -a octets <<< "$address"
  for octet in "${octets[@]}"; do
    [[ $octet == 0 || $octet != 0* ]] || return 1
    [[ ${#octet} -le 3 ]] && ((10#$octet <= 255)) || return 1
  done
}
ipv4() {
  ipv4_literal "$1" && [[ $1 != 0.0.0.0 && $1 != 127.* ]]
}
validate_http_bind_ip() {
  [[ $1 == 127.0.0.1 ]] || ipv4 "$1"
}
validate_trusted_proxy() {
  public_address proxy "$1"
}
validate_transport_deployment() {
  local url=$1
  shift
  if [[ $url == https://* ]]; then
    (($# == 1)) && validate_trusted_proxy "$1" || die 'HTTPS requires exactly one trusted proxy IP address.'
  elif (($# > 0)); then
    die 'Remove the trusted proxy address for Noise.'
  fi
}
client_ipv4() {
  public_address ipv4 "$1"
}
validate_ice_host() {
  public_address "host${2:+-$2}" "$1"
}
validate_turn_ports() {
  local udp=$1 tls=$2 range=$3 first last
  first=${range%%-*}
  last=${range#*-}
  port "$udp" || die 'Invalid TURN UDP port.'
  [[ $tls == 0 ]] || port "$tls" || die 'Invalid TURN TLS port.'
  [[ $range == *-* ]] && port "$first" && port "$last" &&
    ((first >= 1024 && first <= last && last <= 65534 && last - first + 1 <= 1024)) ||
    die 'Invalid TURN UDP relay range. Use FIRST-LAST with up to 1024 ports between 1024 and 65534.'
  ((udp != 7882 && (udp < first || udp > last) && (7882 < first || 7882 > last))) ||
    die 'The TURN UDP listener, relay range and SFU media port must not overlap.'
}
validate_turn_local_route() {
  [[ $1 == true || $1 == false ]] || die 'ROKAT_TURN_LOCAL_ROUTE / --turn-local-route must be true or false.'
}
validate_turn_tls() {
  local host=$1 tls=$2 cert=$3 key=$4
  [[ $tls != 0 ]] || return 0
  [[ $host == *.* && ! $host =~ ^[0-9.]+$ ]] || die 'TURN TLS requires a DNS name matching its certificate.'
  [[ -f $cert && -s $cert && -f $key && -s $key ]] || die 'TURN TLS requires a certificate and private key.'
}
validate_network() {
  local url=$1 node=$2 mode=${3:-}
  if [[ $url == http://* ]]; then
    ipv4 "$node" || die 'Noise requires a public IPv4 address in the server URL.'
    [[ ${url%/} == "http://$node" || ${url%/} == "http://$node:"* ]] || die 'Use the same public IPv4 for Noise and media.'
  elif [[ $url != https://* || $url =~ ^https://[0-9.]+(:[0-9]+)?/?$ || $url == https://\[* ]]; then
    die 'Use a public HTTPS domain for Caddy or an HTTP IPv4 address for Noise.'
  fi
  client_ipv4 "$node" || die 'NODE_IP / --node-ip must be a public IPv4 address.'
  public_address "url${mode:+-$mode}" "$url" || die 'ROKAT_PUBLIC_SERVER_URL must be a public HTTP(S) origin with only public DNS addresses.'
}
load_network() {
  local directory=$1 mode=${2:-}
  # Read individual settings as data; never execute the private .env as shell code.
  network_value() { sed -n "s/^$1=//p" "$directory/.env"; }
  network_public_url=$(network_value ROKAT_PUBLIC_SERVER_URL)
  network_proxy_ip=$(network_value ROKAT_TRUSTED_PROXY_IP)
  network_node_ip=$(network_value NODE_IP)
  if [[ -z $network_node_ip && $network_public_url == http://* ]]; then
    network_node_ip=${network_public_url#http://}
    network_node_ip=${network_node_ip%/}
    network_node_ip=${network_node_ip%%:*}
  fi
  network_bind_ip=$(network_value BIND_IP)
  network_rokat_bind_ip=$(network_value ROKAT_BIND_IP)
  network_rokat_bind_ip=${network_rokat_bind_ip:-$network_bind_ip}
  network_server_port=$(network_value ROKAT_SERVER_PORT)
  network_server_port=${network_server_port:-5080}
  network_stun_port=$(network_value ROKAT_STUN_PORT)
  network_stun_host=$(network_value ROKAT_STUN_HOST)
  network_turn_host=$(network_value ROKAT_TURN_HOST)
  network_turn_port=$(network_value ROKAT_TURN_UDP_PORT)
  network_turn_port=${network_turn_port:-3478}
  network_stun_host=${network_stun_host:-$network_node_ip}
  network_stun_port=${network_stun_port:-$network_turn_port}
  network_turn_tls_port=$(network_value ROKAT_TURN_TLS_PORT)
  network_turn_tls_port=${network_turn_tls_port:-0}
  network_turn_relay_range=$(network_value ROKAT_TURN_RELAY_PORT_RANGE)
  network_turn_relay_range=${network_turn_relay_range:-30000-30049}
  network_turn_local_route=$(network_value ROKAT_TURN_LOCAL_ROUTE)
  network_turn_local_route=${network_turn_local_route:-false}
  validate_network "$network_public_url" "$network_node_ip" "$mode"
  validate_ice_host "$network_turn_host" "$mode" || die 'Set ROKAT_TURN_HOST to a public address.'
  validate_ice_host "$network_stun_host" "$mode" || die 'Set ROKAT_STUN_HOST to a public address.'
  local -a proxies=()
  if [[ -n $network_proxy_ip ]]; then proxies+=("$network_proxy_ip"); fi
  validate_transport_deployment "$network_public_url" "${proxies[@]}"
  [[ $network_bind_ip == 0.0.0.0 ]] || ipv4 "$network_bind_ip" || die 'BIND_IP must identify the local non-loopback IPv4 address for SFU media and TURN.'
  [[ $network_public_url == http://* && $network_rokat_bind_ip == 0.0.0.0 ]] || validate_http_bind_ip "$network_rokat_bind_ip" || die 'Invalid ROKAT_BIND_IP.'
  port "$network_server_port" || die 'Invalid ROKAT_SERVER_PORT.'
  port "$network_stun_port" || die 'Invalid ROKAT_STUN_PORT.'
  validate_turn_ports "$network_turn_port" "$network_turn_tls_port" "$network_turn_relay_range"
  validate_turn_local_route "$network_turn_local_route"
  [[ $network_turn_tls_port != "$network_server_port" || ( $network_bind_ip != 0.0.0.0 && $network_rokat_bind_ip != 0.0.0.0 && $network_rokat_bind_ip != "$network_bind_ip" ) ]] ||
    die 'The TURN TLS port conflicts with the Rokat TCP listener on the same address.'
  unset -f network_value
}
