#!/usr/bin/env bash
# Run only from an independently verified Rokat server source checkout.
set -euo pipefail
umask 077
(( EUID == 0 )) || { echo 'Run on the Proxmox node as root.' >&2; exit 1; }
for command in pct pveversion python3 openssl install flock; do
  command -v "$command" >/dev/null || { echo "Missing command: $command" >&2; exit 1; }
done
python3 -c 'import sys; sys.exit(sys.version_info < (3, 11))'
source_dir=$(cd -- "$(dirname -- "$0")" && pwd -P)
verifier="$source_dir/../scripts/release/verify-release.py"
launcher="$source_dir/launcher.sh"
for file in "$verifier" "$launcher"; do
  [[ -f $file && ! -L $file ]] || { echo "Missing trusted source: $file" >&2; exit 1; }
done
# The key is provisioned independently; this script never downloads or creates it.
[[ -d /etc/rokat/release-keys && ! -L /etc/rokat/release-keys ]] ||
  { echo 'Install the independently verified Rokat publisher key first.' >&2; exit 1; }
shopt -s nullglob
keys=(/etc/rokat/release-keys/*.pem)
(( ${#keys[@]} > 0 )) || { echo 'No trusted publisher key is installed.' >&2; exit 1; }
dest=/usr/local/lib/rokat-proxmox
entry=/usr/local/sbin/rokat-proxmox
[[ ! -L $dest && ! -L /usr/local/lib && ! -L /usr/local/sbin && ! -L $entry ]] ||
  { echo 'Unexpected symbolic link in installation path.' >&2; exit 1; }
install -d -o root -g root -m 755 "$dest"
[[ $(stat -c %u "$dest") == 0 && $((8#$(stat -c %a "$dest") & 022)) == 0 ]]
exec 9<"$dest"
flock -x 9
temp=$(mktemp -d "$dest/.install.XXXXXXXX")
trap 'rm -f -- "$temp/verify-release.py" "$temp/rokat-proxmox"; rmdir -- "$temp"' EXIT
install -o root -g root -m 644 "$verifier" "$temp/verify-release.py"
install -o root -g root -m 755 "$launcher" "$temp/rokat-proxmox"
mv -T -- "$temp/verify-release.py" "$dest/verify-release.py"
mv -T -- "$temp/rokat-proxmox" "$entry"
echo 'Installed. Run rokat-proxmox as root to open the verified Stable menu.'
