#!/usr/bin/env python3
"""Check simultaneous temporary and final backup allocations on their filesystems."""

import os
import shutil
import sys


def required_space(staging, archive, same_filesystem):
    # Leave room for filesystem metadata and growth while the service is still running.
    def reserve(size):
        return max(64 * 1024**2, (size + 9) // 10)

    if same_filesystem:
        total = staging + archive
        return total + reserve(total), None
    return staging + reserve(staging), archive + reserve(archive)


def check_space(temporary, destination, staging, archive):
    if min(staging, archive) < 0:
        raise ValueError("Invalid backup size estimate")
    same = os.stat(temporary).st_dev == os.stat(destination).st_dev
    required_temp, required_dest = required_space(staging, archive, same)
    if shutil.disk_usage(temporary).free < required_temp:
        raise ValueError("Insufficient space for backup staging and archive")
    if required_dest is not None and shutil.disk_usage(destination).free < required_dest:
        raise ValueError("Insufficient space for the backup archive")


if __name__ == "__main__":
    try:
        check_space(sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]))
    except (ValueError, OSError, IndexError) as error:
        sys.exit(f"Backup space check failed: {error}")
