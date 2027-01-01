#!/usr/bin/env bash
# Install a prebuilt native bundle into a new Debian 13 unprivileged LXC.
set -euo pipefail
umask 077

die() { printf '%s\n' "$*" >&2; exit 1; }
# A queued systemd job can wait indefinitely before a unit's own start timeout begins.
run_systemctl() {
  local result=0
  timeout -k 10s 300s systemctl "$@" || result=$?
  case $result in
    0) return 0 ;;
    124|137) die "Timed out after 5 minutes waiting for systemctl $*. Check systemctl list-jobs inside the container." ;;
    *) die "systemctl $* failed (exit $result). Check systemctl --failed inside the container." ;;
  esac
}

# Check the database and the local SFU after both initial startup and the final restart.
wait_for_services() {
  local attempt deadline=$((SECONDS + 180))
  for ((attempt=0; attempt<90 && SECONDS<deadline; attempt++)); do
    if timeout -k 2s 5s systemctl is-active --quiet rokat-server.service &&
      timeout -k 2s 5s systemctl is-active --quiet rokat-sfu.service &&
      curl --fail --silent --max-time 2 http://127.0.0.1:8081/health/ready >/dev/null 2>&1 &&
      curl --fail --silent --max-time 2 http://127.0.0.1:5091/health >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
  done
  die 'Rokat did not become ready. Inspect journalctl -u rokat-server -u rokat-sfu inside the container.'
}

if [[ $# == 1 && $1 == --restart-services ]]; then
  run_systemctl restart rokat-sfu.service rokat-server.service
  exit 0
elif [[ $# == 1 && $1 == --check-ready ]]; then
  wait_for_services
  exit 0
fi

usage() {
  cat <<'EOF'
Internal installer used by create.sh; run only inside a new Debian 13 amd64 LXC.
See create.sh --help for the network options passed to this installer.
EOF
}

bundle='' public_url='' node_ip='' turn_host='' turn_tls_cert='' turn_tls_key='' trusted_proxy=''
turn_udp_port=3478 turn_tls_port=0 turn_relay_port_range=30000-30049
turn_local_route=true
while (($#)); do
  case "$1" in
    --help) usage; exit 0 ;;
    --bundle|--public-url|--node-ip|--turn-host|--turn-udp-port|--turn-tls-port|--turn-tls-cert|--turn-tls-key|--turn-relay-port-range|--turn-local-route|--trusted-proxy)
      (($# >= 2)) || die "Missing value for $1."
      option=${1#--}; option=${option//-/_}
      printf -v "$option" '%s' "$2"
      shift 2 ;;
    *) die "Unknown option: $1." ;;
  esac
done

[[ -n $bundle && -n $public_url && -n $node_ip ]] || die 'The bundle, public server URL and public SFU IP are required.'
if [[ $public_url == http://* ]]; then
  [[ -z $trusted_proxy && $public_url == "http://$node_ip:5080" ]] ||
    die 'Noise uses the matching public IPv4 at http://PUBLIC_IPV4:5080 and has no trusted proxy.'
elif [[ $public_url == https://* ]]; then
  [[ -n $trusted_proxy ]] || die 'Caddy requires an explicit trusted proxy IP.'
else
  die 'Use http://PUBLIC_IPV4:5080 for Noise or https://DOMAIN for Caddy.'
fi
((EUID == 0)) || die 'Run the container installer as root.'
[[ -f $bundle && ! -L $bundle ]] || die 'A regular native bundle archive is required.'
[[ -f /root/rokat-network.sh ]] || die 'Missing network validation helper supplied by create.sh.'
# This helper is part of the repository, not configuration from the bundle.
source /root/rokat-network.sh
turn_host=${turn_host:-$node_ip}
stun_host=$node_ip
stun_port=$turn_udp_port
[[ $turn_udp_port != 7882 ]] || die 'The TURN UDP port conflicts with the SFU media port.'
validate_turn_ports "$turn_udp_port" "$turn_tls_port" "$turn_relay_port_range"
validate_turn_local_route "$turn_local_route"
validate_turn_tls "$turn_host" "$turn_tls_port" "$turn_tls_cert" "$turn_tls_key"
((turn_udp_port >= 1024 && (turn_tls_port == 0 || turn_tls_port >= 1024))) || die 'Use TURN listener ports above 1023 in the LXC.'
[[ $(dpkg --print-architecture) == amd64 ]] || die 'The runtime requires Debian amd64.'
[[ $(systemd-detect-virt --container) == lxc ]] || die 'Run this installer inside the LXC created by create.sh.'
# The OS release is trusted local system metadata.
source /etc/os-release
[[ $ID == debian && $VERSION_ID == 13 ]] || die 'Only Debian 13 is supported by this native bundle.'
for path in /opt/rokat /etc/rokat /var/lib/rokat /etc/systemd/system/rokat-server.service \
    /etc/systemd/system/rokat-sfu.service /etc/systemd/system/rokat-turn-local-route.service; do
  [[ ! -e $path && ! -L $path ]] || die "Fresh installation requires an unused path: $path."
done
! getent passwd rokat >/dev/null || die 'The rokat service account already exists.'
! getent passwd rokat-sfu >/dev/null || die 'The rokat-sfu service account already exists.'

# A bundle may contain ordinary files and directories only. Constrain every name
# before extracting so links, devices, parent traversal and escaped names fail.
staging=$(mktemp -d /var/tmp/rokat-install.XXXXXX)
trap 'rm -rf -- "$staging"' EXIT
tar -tzf "$bundle" > "$staging/members"
tar -tvzf "$bundle" > "$staging/member-types"
awk 'substr($1,1,1)!="-" && substr($1,1,1)!="d" {bad=1} END {exit bad}' "$staging/member-types" ||
  die 'The bundle contains a link, device or another unsupported entry.'
while IFS= read -r member; do
  while [[ $member == ./* ]]; do member=${member#./}; done
  member=${member%/}
  [[ -z $member || $member == . ]] && continue
  [[ $member =~ ^[A-Za-z0-9._/+@=-]+$ && $member != /* && /$member/ != */../* ]] ||
    die 'The bundle contains an unsafe path.'
  case "$member" in
    server|server/*|sfu|sfu/*|ffmpeg|ffmpeg/*|licenses|licenses/*|manifest.json|LICENSE|SOURCES.txt|dependencies.json|SHA256SUMS|share|share/*) ;;
    *) die "Unexpected bundle entry: $member." ;;
  esac
done < "$staging/members"
printf '%s\n' '[7/16] Unpacking and verifying Rokat Server and SFU'
mkdir "$staging/content"
tar -xzf "$bundle" --no-same-owner --no-same-permissions -C "$staging/content"
for path in server/Rokat.Server server/libcoreclr.so server/libRokat.Native.Noise.so sfu/Rokat.Sfu sfu/librokat_pion.so ffmpeg/bin/ffmpeg ffmpeg/bin/ffprobe manifest.json LICENSE dependencies.json SHA256SUMS; do
  [[ -s $staging/content/$path ]] || die "The native bundle is incomplete: $path."
done
(cd -- "$staging/content" && sha256sum --check --strict --status SHA256SUMS) ||
  die 'The native bundle failed its internal SHA-256 verification.'
manifest_value() { sed -n "s/^[[:space:]]*\"$1\":[[:space:]]*\"\([^\"]*\)\".*/\1/p" "$staging/content/manifest.json"; }
manifest_version=$(manifest_value version)
[[ $manifest_version =~ ^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$ ]] ||
  die 'Only stable semantic versions can be installed.'
[[ $(manifest_value kind) == rokat-native-server && $(manifest_value platform) == linux/amd64 &&
   $(manifest_value runtime) == linux-x64 && $(manifest_value distribution) == debian &&
   $(manifest_value distributionVersion) == 13 ]] || die 'The archive is not a Debian 13 Linux x64 Rokat native bundle.'
grep -Eq '^[[:space:]]*"schemaVersion":[[:space:]]*1[[:space:]]*,?$' "$staging/content/manifest.json" ||
  die 'Unsupported native bundle schema.'
grep -Eq '^[[:space:]]*"databaseSchemaVersion":[[:space:]]*[1-9][0-9]{0,8}[[:space:]]*,?$' "$staging/content/manifest.json" ||
  die 'The native bundle has no supported database compatibility epoch.'
validate_install_metadata() {
  grep -Eq '^[[:space:]]*"contractsRevision":[[:space:]]*"[0-9a-f]{40}"[[:space:]]*,?$' "$1" ||
    die 'The native bundle has no valid Contracts source revision.'
  grep -Eq '^[[:space:]]*"databaseMaintenanceVersion":[[:space:]]*1[[:space:]]*,?$' "$1" ||
    die 'The native bundle does not support safe database maintenance.'
  grep -Eq '^[[:space:]]*"maintenanceGateVersion":[[:space:]]*1[[:space:]]*,?$' "$1" ||
    die 'The native bundle does not support the maintenance access gate.'
}
validate_install_metadata "$staging/content/manifest.json"

# The node's locale may not be generated in a minimal Debian template.
export LANG=C.UTF-8 LC_ALL=C.UTF-8 DEBIAN_FRONTEND=noninteractive
# Runtime libraries only; the .NET runtime and media binaries are in the bundle.
printf '%s\n' '[8/16] Updating Debian package lists'
apt-get -o Acquire::Retries=3 update
printf '%s\n' '[9/16] Installing Debian packages'
apt-get -o Acquire::Retries=3 install -y --no-install-recommends \
  ca-certificates curl iproute2 openssl python3 util-linux libc6 libgcc-s1 libstdc++6 \
  libicu76 libssl3t64 libgssapi-krb5-2 zlib1g libwebp7 libwebpmux3 libdav1d7
printf '%s\n' '[10/16] Checking server and media addresses'
validate_network "$public_url" "$node_ip"
if [[ -n $trusted_proxy ]]; then
  validate_transport_deployment "$public_url" "$trusted_proxy"
else
  validate_transport_deployment "$public_url"
fi
if [[ $public_url == http://* ]]; then
  [[ $public_url == "http://$node_ip:5080" ]] || die 'Noise uses the matching public IPv4 at http://PUBLIC_IPV4:5080.'
  [[ -z $trusted_proxy ]] || die 'Noise does not use a trusted proxy.'
fi
validate_ice_host "$turn_host" || die 'Invalid public TURN host.'
validate_ice_host "$stun_host" || die 'Invalid public STUN host.'
# The standard template includes mail and SSH daemons. Administration is via pct;
# removing these packages avoids their resident processes and exposed listeners.
printf '%s\n' '[11/16] Removing mail and SSH servers from the container'
apt-get purge -y --auto-remove postfix openssh-server openssh-sftp-server
apt-get clean
rm -rf -- /var/lib/apt/lists/*

printf '%s\n' '[12/16] Configuring Rokat Server, SFU and TURN'
useradd --system --user-group --home-dir /var/lib/rokat --shell /usr/sbin/nologin rokat
useradd --system --user-group --home-dir /nonexistent --shell /usr/sbin/nologin rokat-sfu
install -d -m 755 /opt/rokat /opt/rokat/releases /etc/rokat
script_dir=$(cd -- "$(dirname -- "$0")" && pwd)
install -m 644 "$script_dir/configure-turn-local-route.sh" /etc/rokat/configure-turn-local-route.sh
install -m 644 "$script_dir/rokat-turn-local-route.service" /etc/systemd/system/
bundle_hash=$(sha256sum "$bundle")
release_name=${bundle_hash:0:16}
release_dir="/opt/rokat/releases/$release_name"
mv -- "$staging/content" "$release_dir"
chown -R root:root "$release_dir"
chmod -R u=rwX,go=rX "$release_dir"
chmod 755 "$release_dir/server/Rokat.Server" "$release_dir/sfu/Rokat.Sfu" \
  "$release_dir/ffmpeg/bin/ffmpeg" "$release_dir/ffmpeg/bin/ffprobe"
ln -s "releases/$release_name" /opt/rokat/current
install -d -m 700 -o rokat -g rokat /var/lib/rokat \
  /var/lib/rokat/logs /var/lib/rokat/secrets /var/lib/rokat/files

sfu_token=$(openssl rand -hex 32)
turn_secret=$(openssl rand -hex 32)
media_api_secret=$(openssl rand -hex 32)
turn_urls="turn:$node_ip:$turn_udp_port?transport=udp"
if [[ $turn_tls_port != 0 ]]; then
  turn_urls+=",turns:$turn_host:$turn_tls_port?transport=tcp"
fi
cat > /etc/rokat/server.env <<EOF
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://0.0.0.0:5080
DOTNET_gcServer=0
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
Rokat__DataDirectory=/var/lib/rokat
Rokat__LogDirectory=/var/lib/rokat/logs
Rokat__SecretDirectory=/var/lib/rokat/secrets
Rokat__Files__RootDirectory=/var/lib/rokat/files
Rokat__Files__FfmpegPath=/opt/rokat/current/ffmpeg/bin/ffmpeg
Rokat__Files__FfprobePath=/opt/rokat/current/ffmpeg/bin/ffprobe
Rokat__PublicServerUrl=$public_url
Rokat__Media__Enabled=true
Rokat__Media__ApiSecret=$media_api_secret
ROKAT_SFU_URL=ws://127.0.0.1:5091/rtc
ROKAT_SFU_TOKEN=$sfu_token
ROKAT_SFU_PROFILE=media
ROKAT_SFU_STUN_URLS=stun:$node_ip:$turn_udp_port
ROKAT_SFU_TURN_URLS=$turn_urls
ROKAT_SFU_TURN_SECRET=$turn_secret
DirectMessages__StunPort=$turn_udp_port
DirectMessages__StunHost=$node_ip
DirectMessages__TurnHost=$node_ip
DirectMessages__TurnUdpPort=$turn_udp_port
DirectMessages__TurnRelayPortRange=$turn_relay_port_range
Rokat__Metrics__SfuPrometheusUrl=http://127.0.0.1:5091/metrics
Rokat__Metrics__CollectContainerNetwork=true
EOF
if [[ -n $trusted_proxy ]]; then
  printf 'Rokat__TrustedProxyIp=%s\n' "$trusted_proxy" >> /etc/rokat/server.env
fi
chmod 600 /etc/rokat/server.env

cat > /etc/rokat/sfu.env <<EOF
ASPNETCORE_URLS=http://127.0.0.1:5091
GOMAXPROCS=1
DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0
LD_LIBRARY_PATH=/opt/rokat/current/sfu
ROKAT_SFU_TOKEN=$sfu_token
ROKAT_SFU_PROFILE=media
ROKAT_SFU_UDP_PORT=7882
ROKAT_SFU_ADVERTISED_IPS=$node_ip
ROKAT_SFU_TURN_UDP_ADDR=0.0.0.0:$turn_udp_port
ROKAT_SFU_TURN_SECRET=$turn_secret
ROKAT_SFU_TURN_REALM=rokat
ROKAT_SFU_TURN_ADVERTISED_IP=$node_ip
ROKAT_SFU_TURN_RELAY_ADDR=0.0.0.0
ROKAT_TURN_RELAY_PORT_RANGE=$turn_relay_port_range
ROKAT_TURN_LOCAL_ROUTE=$turn_local_route
EOF
chmod 640 /etc/rokat/sfu.env
chown root:rokat-sfu /etc/rokat/sfu.env
if [[ $turn_tls_port != 0 ]]; then
  printf 'ROKAT_SFU_TURN_TLS_ADDR=0.0.0.0:%s\n' "$turn_tls_port" >> /etc/rokat/sfu.env
  install -d -m 750 -o root -g rokat-sfu /etc/rokat/turn-tls
  install -m 640 -o root -g rokat-sfu -- "$turn_tls_cert" /etc/rokat/turn-tls/cert.pem
  install -m 640 -o root -g rokat-sfu -- "$turn_tls_key" /etc/rokat/turn-tls/key.pem
  cat >> /etc/rokat/sfu.env <<'EOF'
ROKAT_SFU_TURN_TLS_CERT_FILE=/etc/rokat/turn-tls/cert.pem
ROKAT_SFU_TURN_TLS_KEY_FILE=/etc/rokat/turn-tls/key.pem
EOF
fi
unset sfu_token turn_secret media_api_secret

# Avoid mount-namespace sandbox settings that require nesting in an LXC.
cat > /etc/systemd/system/rokat-sfu.service <<'EOF'
[Unit]
Description=Rokat Pion SFU
Requires=rokat-turn-local-route.service
After=rokat-turn-local-route.service

[Service]
Type=simple
User=rokat-sfu
Group=rokat-sfu
WorkingDirectory=/opt/rokat/current/sfu
EnvironmentFile=/etc/rokat/sfu.env
# Pion snapshots interfaces at startup. Wait for IPv4 on eth0 independently of DHCPv6.
TimeoutStartSec=210s
ExecStartPre=/usr/bin/timeout 180s /bin/sh -c 'until /usr/sbin/ip -4 -o addr show dev eth0 scope global up | /usr/bin/grep -qw inet; do /bin/sleep 1; done'
ExecStart=/opt/rokat/current/sfu/Rokat.Sfu
Restart=on-failure
RestartSec=5
TimeoutStopSec=30
UMask=0077
NoNewPrivileges=true
CapabilityBoundingSet=
LimitNOFILE=65536

[Install]
WantedBy=multi-user.target
EOF
cat > /etc/systemd/system/rokat-server.service <<'EOF'
[Unit]
Description=Rokat application server
Wants=rokat-sfu.service
After=rokat-sfu.service

[Service]
Type=simple
User=rokat
Group=rokat
WorkingDirectory=/opt/rokat/current/server
EnvironmentFile=/etc/rokat/server.env
ExecStart=/opt/rokat/current/server/Rokat.Server
Restart=on-failure
RestartSec=5
TimeoutStopSec=30
UMask=0077
NoNewPrivileges=true
CapabilityBoundingSet=
LimitNOFILE=65536

[Install]
WantedBy=multi-user.target
EOF
chmod 644 /etc/systemd/system/rokat-sfu.service /etc/systemd/system/rokat-server.service
install -d -m 755 /etc/systemd/journald.conf.d
cat > /etc/systemd/journald.conf.d/rokat.conf <<'EOF'
[Journal]
SystemMaxUse=64M
RuntimeMaxUse=16M
EOF
chmod 644 /etc/systemd/journald.conf.d/rokat.conf
printf '%s\n' '[13/16] Starting Rokat Server and SFU'
run_systemctl restart systemd-journald.service
run_systemctl daemon-reload
run_systemctl enable --now rokat-sfu.service rokat-server.service

printf '%s\n' '[14/16] Waiting for Rokat Server and SFU to respond'
wait_for_services
printf '%s\n' 'Native Rokat installation completed. Secrets were not printed.'
