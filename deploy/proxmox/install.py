#!/usr/bin/env python3
"""Run the Proxmox wizard from a verified set of master sources, installing Stable binaries."""

import base64
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile


ARCHIVE = "https://codeload.github.com/rokat-project/rokat-server/tar.gz/refs/heads/master"
PREFIX = "rokat-server-master/deploy/"
TEMPLATE = "proxmox/rokat-proxmox.sh.in"
VERIFIER = "scripts/release/verify-release.py"

# Pin the inputs to this launcher so a partial rollout fails before any source is run.
FILES = {
    "prod/configure-turn-local-route.sh": "88aa9ac13df479d42d3b1cbd8bf1c0de9770ee22b170f586bab8b748aca9e5aa",
    "prod/network.sh": "059924b11de9bdff60a67d33e2424eac02e753afaf98d558637d497d8ae6d79f",
    "prod/public-address.py": "b8c24379d58726a7d6e02c1f574917cedf0a581b34b36ca10d6741be72194aac",
    "proxmox/create.sh": "f4e6d9a83d5cdf8df8b42d6209c974585bb6ee71a243f4d832abacd2f1dfb6ad",
    "proxmox/install-container.sh": "7e10309a7b81aee13239e1c3afebd1f8e03fe9c21dad61402a99cae82406c5c1",
    "proxmox/rokat-proxmox.sh.in": "7e6c03980783508552072b31672c6593cb3ce5348cad7c0c167f54234991f7a6",
    "proxmox/rokat-turn-local-route.service": "f3450a6635cf4a717e72624ec0523b8cdb8c059cad17ca8b09441732c23b4957",
    "proxmox/setup-host-network.sh": "1513fd54d93437835623dccad2e1a43fb643bd20b06f07706b30af6205b0c22a",
    "proxmox/update-container.sh": "a0086f53878cedb8e0b817e5c493713d5ae8088df946f2062f40b23f2aa7e298",
    "proxmox/wizard.py": "5b87d9193b2313cddc58245b95ade8dbb9cbae2095460f150d136cbee9c40962",
    "scripts/release/update-journal.py": "aed3affd4567bb655a15c525dc23dd2ed3ab7addfed1a706eb799aa1b7f7a58a",
    "scripts/release/verify-release.py": "d7fd434c7ab94606f46f711e3b16c30509f1a36dcc1473ae1bc9043eadb2f0c6",
}

# Trusted public SPKI for signed Rokat Stable releases. Operator keys take precedence.
RELEASE_KEYS = {
    "e0bd51f316d8a48c08ae1d561d9d82661f6b089a8cd492cf7bcb5ba029bc5f25": (
        "MIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEAwdiBZNeMyISy7cQZjYEcVJiiZb7XnYSH93f9CeKjIFYl"
        "pfG8I3FVKHbwxRH4hSlRJZ/xsXN5TEBw7A4neUEEa5kbSqXSUfydDk6Mvw5fsQcdwQMXsst1OQs4vkHr5YbBmh4K"
        "ZvYYlo8yAMy+FN/sjM1K1e9KEOC3QLeGOAOGd+6FX35aM75Jn9qZLiMGJySHYQh2QxUPm0vpXTfEgHqYVs0MLYuD"
        "Gbk7fGe8s8D6Ng7z3d2yx2ehpDnOfUWudd4jzC6RjFMzF3fTxkCM3nikB4JspUhjK9c+ECvoVMwejWL+aM73095t"
        "OnPeZSygGAdVHHhFmLZqLgb81dpEa+uQR30nuvlI0tA05fP+LltFxdEwuQ1hTReh7RsT69P4jHQi2nCUWdyEpj9g"
        "XoOmxlUD3r9GjmkZknHWAg8Y62mxd8Xj7fV73Vs6v6PwULP0fpJt48cviDyYVFaDkK13HLTyYmrS2TuGY5hyl0Gx"
        "11iS+3bLqzlO6t7icWi9sTCsor0IoguN/4PIgm+l5nSi7aC9iY275JDfNLLDeamYQCHwuezCgGdV/ub7PDmsSfzO"
        "W59pbSCXYxRvVIs8YaRNYNzpQ8IL+gxRScF2B7GDWGFt4BvTLpD/48dyum2Q2kaqj2kXE4TeV4yf8FTq+qtyLgz/"
        "5zj4IbGLeoSOTH8RCC71ej0CAwEAAQ=="
    ),
}


def build_helper(archive: Path, output: Path) -> None:
    """Read only pinned regular files. Never extract repository paths on the node."""
    files = {}
    with tarfile.open(archive, "r|gz") as source:
        for member in source:
            if not member.name.startswith(PREFIX):
                continue
            name = member.name[len(PREFIX):]
            if name not in FILES:
                continue
            if name in files or not member.isreg() or not 0 < member.size <= 1024 * 1024:
                raise ValueError(f"Invalid installer file: {name}")
            data = source.extractfile(member).read()
            if hashlib.sha256(data).hexdigest() != FILES[name]:
                raise ValueError(f"Installer file changed: {name}. Download the launcher again.")
            files[name] = data
    missing = FILES.keys() - files.keys()
    if missing:
        raise ValueError(f"Missing installer files: {', '.join(sorted(missing))}")

    # Use the same standalone format as the release helper, including the verifier's trust slot.
    template = files.pop(TEMPLATE)
    slot = b"EMBEDDED_KEYS = {}"
    if files[VERIFIER].count(slot) != 1:
        raise ValueError("Missing or ambiguous release verification key slot")
    files[VERIFIER] = files[VERIFIER].replace(slot, b"EMBEDDED_KEYS = " + json.dumps(RELEASE_KEYS).encode("ascii"))
    payload = io.BytesIO()
    with tarfile.open(fileobj=payload, mode="w:gz") as bundle:
        for name, data in files.items():
            entry = tarfile.TarInfo("deploy/" + name)
            entry.size = len(data)
            bundle.addfile(entry, io.BytesIO(data))
    output.write_bytes(template + b"__ROKAT_PAYLOAD_BELOW__\n" + base64.encodebytes(payload.getvalue()))


def main() -> int:
    if os.geteuid() != 0 or not shutil.which("pct") or not shutil.which("pveversion"):
        sys.exit("Run this installer as root on a Proxmox VE node.")
    with tempfile.TemporaryDirectory(prefix="rokat-master-", dir="/var/tmp") as work:
        archive = Path(work) / "master.tar.gz"
        helper = Path(work) / "rokat-proxmox.sh"
        print("Downloading Rokat Proxmox wizard from GitHub (master)...", flush=True)
        subprocess.run(["curl", "-fsSL", "--retry", "2", "--max-time", "120",
                        "--max-filesize", "33554432", "-o", str(archive), ARCHIVE], check=True)
        build_helper(archive, helper)
        return subprocess.call(["bash", str(helper)])


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, tarfile.TarError, EOFError, subprocess.CalledProcessError) as error:
        sys.exit(f"Cannot start Rokat installer: {error}")
    except KeyboardInterrupt:
        sys.exit(130)
