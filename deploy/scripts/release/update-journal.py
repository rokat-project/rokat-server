#!/usr/bin/env python3
"""Persist deployment progress and retain a receipt after the gate opens."""

import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile


def now():
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")


def flush_directory(directory):
    if os.name == "posix":
        fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def persist(journal, data, create=False):
    data["updatedAt"] = now()
    with tempfile.NamedTemporaryFile(mode="w", dir=journal.parent, delete=False) as file:
        temporary = Path(file.name)
        json.dump(data, file)
        file.flush()
        os.fsync(file.fileno())
    try:
        if create:
            # Never replace an unresolved operation, even when two helpers race.
            os.link(temporary, journal)
        else:
            os.replace(temporary, journal)
    finally:
        temporary.unlink(missing_ok=True)
    flush_directory(journal.parent)


def begin(journal, kind, current, target, schema, target_schema, *args):
    data = dict(currentVersion=current, targetVersion=target, currentSchema=int(schema),
                targetSchema=int(target_schema), phase="prepared", startedAt=now(), result="pending")
    if kind == "compose":
        old, new, backup, old_manifest, new_manifest, server, sfu = args
        previous = Path(old_manifest)
        data.update(action="update", currentBundle=old, targetBundle=new, backup=backup,
                    currentManifestSha256=hashlib.sha256(previous.read_bytes()).hexdigest() if previous.is_file() else None,
                    targetManifestSha256=hashlib.sha256(Path(new_manifest).read_bytes()).hexdigest(),
                    currentServerImageId=server, currentSfuImageId=sfu)
    else:
        action, ctid = args
        data.update(action=action, container=ctid, target=target)
    persist(journal, data, create=True)


def archive_if_finished(journal, data):
    # A power loss can separate the durable terminal write from the final rename.
    # Callers hold the same deployment lock for recovery and a normal transition.
    if data.get("result") not in ("resumed", "updated", "rolled-back", "recovered"):
        return
    expected = f"ct-{data['container']}-operation.json" if "container" in data else "operation.json"
    if (journal.name != expected or not data.get("installedVersion")
            or type(data.get("installedSchema")) is not int or data["installedSchema"] < 1):
        raise ValueError("Invalid completed update journal")
    receipt = journal.with_name(journal.name.removesuffix("operation.json") + "last-operation.json")
    os.replace(journal, receipt)
    flush_directory(journal.parent)


def record(journal, command, *args):
    if not journal.name.endswith("operation.json") or journal.is_symlink():
        raise ValueError("Invalid deployment journal")
    if command in ("compose", "lxc"):
        begin(journal, command, *args)
        return
    if command == "finalize" and not journal.exists():
        return
    data = json.loads(journal.read_text(encoding="utf-8"))
    if command == "finalize":
        archive_if_finished(journal, data)
        return
    if command == "phase":
        data["phase"], = args
    elif command == "backup":
        volume, external, digest = args
        data.update(phase="backed-up", backupVolume=volume, externalBackup=external, externalSha256=digest)
    elif command == "failed":
        data["result"] = "recovery-required"
    elif command == "finish":
        if args == ("resumed",):
            result, active, schema = "resumed", data["currentVersion"], data["currentSchema"]
        else:
            result, active, schema = args
        data.update(result=result, installedVersion=active, installedSchema=int(schema))
    else:
        raise ValueError("Invalid journal operation")
    persist(journal, data)
    if command == "finish":
        archive_if_finished(journal, data)


if __name__ == "__main__":
    record(Path(sys.argv[1]), *sys.argv[2:])
