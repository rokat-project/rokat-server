#!/usr/bin/env bash
# Raise host UDP socket buffer limits for the unprivileged Rokat LXC without lowering existing values.
set -euo pipefail

die() { printf '%s\n' "$*" >&2; exit 1; }
((EUID == 0)) || die 'Run this script as root on the Proxmox node.'

minimum=$((16 * 1024 * 1024))
config=/etc/sysctl.d/90-rokat-sfu.conf
configured_receive=0
configured_send=0
if [[ -e $config ]]; then
  grep -Fxq '# Persistent UDP socket buffer limits for Rokat SFU media traffic.' "$config" ||
    die "Refusing to overwrite an existing sysctl file: $config."
  configured_receive=$(sed -n 's/^net\.core\.rmem_max=//p' "$config")
  configured_send=$(sed -n 's/^net\.core\.wmem_max=//p' "$config")
  [[ $configured_receive =~ ^[0-9]+$ && $configured_send =~ ^[0-9]+$ ]] ||
    die "Invalid UDP socket buffer limits in $config."
fi
read -r current_receive < <(sysctl -n net.core.rmem_max)
read -r current_send < <(sysctl -n net.core.wmem_max)
[[ $current_receive =~ ^[0-9]+$ && $current_send =~ ^[0-9]+$ ]] || die 'Could not read UDP socket buffer limits.'
receive=$((current_receive < minimum ? minimum : current_receive))
send=$((current_send < minimum ? minimum : current_send))
receive=$((10#$configured_receive > receive ? 10#$configured_receive : receive))
send=$((10#$configured_send > send ? 10#$configured_send : send))

if ((current_receive < receive)); then
  sysctl -w "net.core.rmem_max=$receive" >/dev/null
fi
if ((current_send < send)); then
  sysctl -w "net.core.wmem_max=$send" >/dev/null
fi
temporary=$(mktemp /etc/sysctl.d/.rokat-sfu.XXXXXX)
trap 'rm -f -- "$temporary"' EXIT
cat > "$temporary" <<EOF
# Persistent UDP socket buffer limits for Rokat SFU media traffic.
net.core.rmem_max=$receive
net.core.wmem_max=$send
EOF
chmod 644 -- "$temporary"
mv -fT -- "$temporary" "$config"
trap - EXIT
printf 'Host UDP socket buffer limits: receive=%s send=%s.\n' "$receive" "$send"
