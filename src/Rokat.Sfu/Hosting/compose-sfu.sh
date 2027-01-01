#!/usr/bin/env bash
# Read the validated server settings and credentials before the native library starts.
set +x
set -euo pipefail

fail() {
  printf '%s\n' 'SFU settings or credentials are missing, invalid or inconsistent. Check the server startup and shared volume.' >&2
  exit 1
}

credentials=/run/rokat/sfu-credentials
[[ -f $credentials && -r $credentials ]] || fail
# Bash read skips NUL bytes. Check the file before reading it as text.
size=$(wc -c < "$credentials") || fail
((size > 0 && size <= 16384)) || fail
iconv -f UTF-8 -t UTF-8 "$credentials" > /dev/null 2>&1 || fail
cmp -s "$credentials" <(tr -d '\000' < "$credentials") || fail
{
  IFS= read -r token || fail
  IFS= read -r turn_secret || fail
  if IFS= read -r extra || [[ -n $extra ]]; then fail; fi
} < "$credentials"
[[ $token != *$'\r'* && $turn_secret != *$'\r'* ]] || fail
export LC_ALL=C.UTF-8
[[ $turn_secret == *[![:space:]]* && $token != "$turn_secret" ]] || fail
valid_credentials() {
  local LC_ALL=C
  # The bearer token must consist of visible ASCII characters.
  [[ $token != *[![:graph:]]* ]] && (( ${#token} >= 32 && ${#turn_secret} >= 32 ))
}
valid_credentials || fail
# The image defines an empty token by default. Explicit nonempty overrides
# must agree with the server's credentials.
[[ -z ${ROKAT_SFU_TOKEN:-} || $ROKAT_SFU_TOKEN == "$token" ]] || fail
[[ -z ${ROKAT_SFU_TURN_SECRET:-} || $ROKAT_SFU_TURN_SECRET == "$turn_secret" ]] || fail
export ROKAT_SFU_TOKEN="$token" ROKAT_SFU_TURN_SECRET="$turn_secret"
export ROKAT_SFU_TURN_UDP_ADDR="${ROKAT_SFU_TURN_UDP_ADDR-0.0.0.0:3478}"
# Read data literally. Do not execute configuration as shell code.
settings=/run/rokat/sfu-settings
[[ -f $settings && -r $settings ]] || fail
size=$(wc -c < "$settings") || fail
((size > 0 && size <= 128)) || fail
cmp -s "$settings" <(tr -d '\000' < "$settings") || fail
{
  IFS= read -r ip || fail
  IFS= read -r rooms || fail
  IFS= read -r capacity || fail
  IFS= read -r range || fail
  if IFS= read -r extra || [[ -n $extra ]]; then fail; fi
} < "$settings"
[[ $ip =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ && $range =~ ^[0-9]{4,5}-[0-9]{4,5}$ ]] || fail
[[ $rooms =~ ^[1-9][0-9]{0,3}$ && $capacity =~ ^[1-9][0-9]?$ ]] || fail
(( rooms <= 4096 && capacity >= 2 && capacity <= 32 )) || fail
share_setting() {
  [[ -z ${!1:-} || ${!1} == "$2" ]] || fail
  export "$1=$2"
}
share_setting ROKAT_SFU_ADVERTISED_IPS "$ip"
share_setting ROKAT_SFU_TURN_ADVERTISED_IP "$ip"
share_setting ROKAT_SFU_MAX_ROOMS "$rooms"
share_setting ROKAT_SFU_ROOM_CAPACITY "$capacity"
share_setting ROKAT_TURN_RELAY_PORT_RANGE "$range"
share_setting ROKAT_SFU_PROFILE media
share_setting ROKAT_SFU_SOURCE_COUNT 4
# Route packets between the co-located SFU and TURN sockets inside this network.
export ROKAT_SFU_COMPOSE=1
exec /app/Rokat.Sfu "$@"
