#!/usr/bin/env bash
# Fetch the signed helper before executing it, using an independently trusted verifier.
set -euo pipefail
umask 077
(( EUID == 0 )) || { echo 'Run on the Proxmox node as root.' >&2; exit 1; }
command -v pct >/dev/null && command -v pveversion >/dev/null ||
  { echo 'This command is for a Proxmox node.' >&2; exit 1; }
verifier=/usr/local/lib/rokat-proxmox/verify-release.py
for path in "$(dirname -- "$verifier")" "$verifier"; do
  [[ ! -L $path && $(stat -c %u "$path") == 0 &&
     $((8#$(stat -c %a "$path") & 022)) == 0 ]] ||
    { echo 'The local verifier must be protected and owned by root.' >&2; exit 1; }
done
work=$(mktemp -d /var/tmp/rokat-bootstrap.XXXXXXXX)
trap 'rm -f -- "$work/manifest.json" "$work/rokat-proxmox.sh"; rmdir -- "$work"' EXIT
python3 "$verifier" fetch --output "$work/manifest.json" --no-state
python3 "$verifier" download "$work/manifest.json" proxmox "$work/rokat-proxmox.sh"
bash "$work/rokat-proxmox.sh"
