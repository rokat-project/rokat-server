#!/usr/bin/env python3
"""Extract a verified Compose release into a new private staging directory."""

import argparse
from pathlib import Path, PurePosixPath
import re
import shutil
import sys
import tarfile


def unpack(archive, directory, root):
    if not re.fullmatch(r"Rokat-server-[0-9]+\.[0-9]+\.[0-9]+-[0-9a-f]{12}-linux-x64-compose", root):
        raise ValueError("Invalid bundle directory name")
    destination = Path(directory)
    if not destination.is_dir() or any(destination.iterdir()):
        raise ValueError("The staging directory must be empty")
    seen, size = set(), 0
    with tarfile.open(archive, "r:gz") as source:
        for member in source:
            name = member.name.rstrip("/")
            parts = name.split("/")
            if (not name or parts[0] != root or any(p in ("", ".", "..") for p in parts)
                    or not re.fullmatch(r"[A-Za-z0-9._/-]+", name)
                    or not (member.isdir() or member.isfile()) or name in seen):
                raise ValueError("Unsafe or duplicate bundle entry")
            seen.add(name)
            size += member.size
            if len(seen) > 5000 or size > 4 * 1024**3 or member.size < 0:
                raise ValueError("Bundle exceeds the extraction limits")
            target = destination.joinpath(*PurePosixPath(name).parts)
            if member.isdir():
                target.mkdir(parents=True, exist_ok=True)
            else:
                target.parent.mkdir(parents=True, exist_ok=True)
                with source.extractfile(member) as content, target.open("xb") as output:
                    shutil.copyfileobj(content, output, 1024 * 1024)
                target.chmod(0o755 if name.endswith(".sh") else 0o644)
    for required in ("release.env", "SHA256SUMS", "prod/operations.sh", "prod/update.sh",
                     "prod/compose.yaml", "prod/compose.mariadb.yaml",
                     "scripts/release/verify-release.py", "scripts/release/update-journal.py"):
        if not (destination / root / required).is_file():
            raise ValueError(f"Incomplete Compose release: {required}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive")
    parser.add_argument("directory")
    parser.add_argument("root")
    args = parser.parse_args()
    try:
        unpack(args.archive, args.directory, args.root)
    except (ValueError, OSError, tarfile.TarError) as error:
        print(f"Cannot extract Compose bundle: {error}", file=sys.stderr)
        sys.exit(1)
