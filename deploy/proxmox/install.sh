#!/usr/bin/env bash
# Keep stdin attached to the terminal for the interactive Proxmox wizard.
set -euo pipefail

if ! python3 -I -c 'import sys; sys.exit(sys.version_info < (3, 11))' 2>/dev/null; then
  echo 'Rokat requires Python 3.11 or later on the Proxmox node.' >&2
  exit 1
fi

f=$(mktemp)
trap 'rm -f -- "$f"' EXIT
curl -fsSL --retry 2 https://raw.githubusercontent.com/rokat-project/rokat-server/master/deploy/proxmox/install.py -o "$f"
echo "bba84a276cc96e8dec550a323f94bfb92d67e215c90ac0e30c60186b78954090  $f" | sha256sum -c -
python3 -I "$f"
