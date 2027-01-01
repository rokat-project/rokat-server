#!/usr/bin/env bash
# Optional kernel route for co-located TURN relays and the SFU.
set -euo pipefail

route_table=40347
relay_to_relay=4200
relay_to_sfu=4201
sfu_to_relay=4202

clear_route() {
  local priority
  for priority in "$relay_to_relay" "$relay_to_sfu" "$sfu_to_relay"; do
    ip -4 rule del pref "$priority" table "$route_table" 2>/dev/null || true
  done
  ip -4 route flush table "$route_table" type local dev lo 2>/dev/null || true
}

as_server_user() {
  export HOME=/home/app
  exec setpriv --reuid=1654 --regid=1654 --clear-groups --no-new-privs \
    --inh-caps=-all --ambient-caps=-all "$@"
}

case "${1:-}" in
  serve)
    # Docker can restart the container without invoking operations.sh. Rebuild
    # the routes in the new namespace before handing PID 1 to the image's user.
    shift
    # Use the same public IPv4 and range as the server, including in Noise mode.
    if [[ -z ${ROKAT_SFU_TURN_ADVERTISED_IP:-} ]]; then
      if [[ -n ${Rokat__MediaIp:-} ]]; then
        export ROKAT_SFU_TURN_ADVERTISED_IP=$Rokat__MediaIp
      elif [[ ${Rokat__PublicServerUrl:-} == http://* ]]; then
        address=${Rokat__PublicServerUrl#http://}
        address=${address%/}
        address=${address%%:*}
        if [[ $address =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]; then
          export ROKAT_SFU_TURN_ADVERTISED_IP=$address
        fi
      fi
    fi
    : "${ROKAT_SFU_TURN_ADVERTISED_IP:?Set Rokat__MediaIp for Caddy or use a public IPv4 in the Noise URL.}"
    export ROKAT_TURN_RELAY_PORT_RANGE=${DirectMessages__TurnRelayPortRange:-30000-30049}
    /bin/bash "$0" apply
    as_server_user dotnet Rokat.Server.dll "$@"
    ;;
  ready)
    # Docker runs probes as the configured entrypoint user, independently of PID 1.
    ip -4 rule show | grep -E '^4200:.* lookup 40347$' >/dev/null
    as_server_user /bin/sh -ec '
      curl --noproxy "*" -fs --max-time 2 http://127.0.0.1:8081/health/ready
      readlink /proc/self/ns/net > /run/rokat/ready.tmp
      mv /run/rokat/ready.tmp /run/rokat/ready'
    ;;
  clear) clear_route; exit 0 ;;
  apply) ;;
  *) printf '%s\n' 'Use configure-turn-local-route.sh apply|clear|serve|ready.' >&2; exit 1 ;;
esac

case "${ROKAT_TURN_LOCAL_ROUTE:-true}" in
  false) exit 0 ;;
  true) ;;
  *) printf '%s\n' 'ROKAT_TURN_LOCAL_ROUTE must be true or false.' >&2; exit 1 ;;
esac

if ! command -v ip >/dev/null; then
  printf '%s\n' 'The local TURN route requires iproute2. Use the updated Rokat image or set ROKAT_TURN_LOCAL_ROUTE=false.' >&2
  exit 1
fi

address=${ROKAT_SFU_TURN_ADVERTISED_IP:?}
ports=${ROKAT_TURN_RELAY_PORT_RANGE:?}
sfu_port=${ROKAT_SFU_UDP_PORT:-7882}

clear_route
trap 'clear_route; printf "%s\n" "Could not configure the local TURN route. Set ROKAT_TURN_LOCAL_ROUTE=false if the platform cannot install it." >&2' ERR
ip -4 route replace local "$address/32" dev lo src "$address" table "$route_table"
# A hairpin NAT may replace the relay's public source with a private gateway IP.
# Route both directions locally so ICE and TURN see the advertised endpoint.
ip -4 rule add pref "$relay_to_sfu" to "$address/32" ipproto 17 sport "$ports" dport "$sfu_port" lookup "$route_table"
ip -4 rule add pref "$sfu_to_relay" to "$address/32" ipproto 17 sport "$sfu_port" dport "$ports" lookup "$route_table"
ip -4 rule add pref "$relay_to_relay" to "$address/32" ipproto 17 sport "$ports" dport "$ports" lookup "$route_table"
