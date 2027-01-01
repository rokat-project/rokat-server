# Updating Rokat Server

**English** · [Русский](updates.md)

The infrastructure owner initiates updates. The client displays release details
and a link to this guide. The server does not update on a schedule. Active
connections and calls are interrupted during the operation.

Backups must include the consistent database, files, configuration and entire
secrets directory, including `transport-identity.v1`. The identity key is
linked to client trust pins. Restore it together with the corresponding database.
If the schema does not match, stop and use a compatible bundle and consistent backup.

## Trusted release keys

By default, the verifier checks the release signature using the bundled public
keys. If `/etc/rokat/release-keys` exists on the host, the verifier uses only
the keys in that directory. An empty directory or a missing or invalid key
causes verification to fail without falling back to the bundled keys.

If you manage the keys yourself, obtain public RSA keys of at least 3072 bits
through an independent trusted channel. Save each key in PEM format. Name the
file with the lowercase SHA-256 fingerprint of its DER-encoded SubjectPublicKeyInfo
followed by `.pem`. The directory, its parents and the key files must be owned
by root. Disable write access for the group and other users. Keep the previous
key as long as you may need to roll back to a release signed with it.

## Docker Compose

These commands use the [release bundle scripts](bundle.en.md).
For an existing single-file SQLite project, first [configure the maintenance scripts](bundle.en.md#adopt-a-running-sqlite-project).

Run these commands from the installed release directory. Replace the configuration path if needed. New bundles are placed beside the current one by default. Release directories must be owned by the operator and writable only by them.

```sh
sudo bash prod/update.sh --config-dir /srv/rokat/config check
sudo bash prod/update.sh --config-dir /srv/rokat/config apply
```

Use the new release directory for subsequent maintenance. If the database schema is incompatible, the update stops.

The helper finds and verifies the release automatically, then pulls the server and SFU images.
The operation blocks parallel maintenance commands, closes user access, stops writes
and creates a backup. It checks the archive structure, current schema and
readiness of the server and SFU before reopening access.
SQLite and Compose-managed MariaDB are supported. External MariaDB is not supported
by the current Compose configuration.

The backup, checksum and operation journal are stored in `<config-dir>.update`.
Keep the directory private because the archive contains secrets.
During the update, `operation.json` records the source and target versions,
schema versions, stage and backup path. After a successful startup or return
to the previous working bundle, `last-operation.json` shows the result and actual
running version. If an error occurs before copying finishes, the archive at the
specified path may not exist. If the process is interrupted between recording the
result and renaming the journal, the next check completes the move from
`operation.json` to `last-operation.json` under a lock.
Keep backups separately from the production host and verify their integrity.

Both bundles must use maintenance gate version 1 and the same schema.
If the new build fails to start, the helper attempts to restore the original
bundle before replacing the manifest. After writing the new manifest, a failure
to reopen access leaves a journal for checking the target release. Until the actual
schema is established, do not run old binaries or remove `.rokat-maintenance`
from the data volume. Check the journal, container state and logs.
For recovery to a supported release, select its bundle and signed manifest.
The `<config-dir>.update` directory holds `target-manifest.json` and, after the
first successful signed update, `current-manifest.json`. For the target release
after reviewing the journal:

```sh
sudo bash /srv/rokat/releases/TARGET/prod/operations.sh \
  --config-dir /srv/rokat/config \
  --release-manifest /srv/rokat/config.update/target-manifest.json recover-up
```

`recover-up` checks the actual schema and starts services with access closed.
If the check fails, restore a consistent backup into a separate project using
`restore`, then verify the data and network settings. After successfully checking
the target release, reopen access:

```sh
sudo bash /srv/rokat/releases/TARGET/prod/operations.sh \
  --config-dir /srv/rokat/config \
  --release-manifest /srv/rokat/config.update/target-manifest.json recover-open
```

The command checks the schema and readiness again, saves the manifest and removes
the journal. For a separately restored project, use `maintenance-open` after
confirming readiness. Never automatically overwrite a working database with an old backup.

## Restore a backup into a new project

Restore the server from a consistent backup into a new Compose project. Stop the
original server and block incoming traffic to the restored deployment until
verification finishes. Transfer the archive, checksum, verified bundle and
corresponding signed manifest through a secure channel. The backup schema must
match the bundle schema.

Set the actual bundle and archive paths, a new empty configuration directory and
a project name different from the original. Run as root:

```bash
set -euo pipefail
umask 077
: "${BUNDLE:?Set the verified release directory}"
: "${MANIFEST:?Set the signed release manifest path}"
: "${BACKUP:?Set the backup archive path}"
: "${CONFIG:?Set a new configuration directory}"
: "${PROJECT:?Set a new Compose project name}"
[[ ! -e "$CONFIG" ]]
[[ "$(sha256sum "$BACKUP" | awk '{print $1}')" == "$(awk 'NR==1 {print $1}' "$BACKUP.sha256")" ]]
IFS=$'\t' read -r _ _ server_image sfu_image < <(
  python3 "$BUNDLE/scripts/release/verify-release.py" fields "$MANIFEST"
)
docker pull "$server_image"
docker pull "$sfu_image"
ops() {
  bash "$BUNDLE/prod/operations.sh" --config-dir "$CONFIG" --project-name "$PROJECT" --release-manifest "$MANIFEST" "$@"
}
ops verify-backup "$BACKUP"
ops restore "$BACKUP"
```

The restored configuration preserves the server addresses and identity.
Before startup, make sure the bind addresses belong to the new host, and the
public URL, SFU and TURN will be reachable by clients after opening access.
If the infrastructure changed, update the restored `.env` network parameters
according to the [network guide](network.en.md). Do not change the identity key
separately from the restored database.

```bash
ops restore-check
ops up
ops status
```

If the schema does not match, access remains closed. Use the corresponding release.
Check service health, the journal and restored data. After successful verification,
open the maintenance gate with `ops maintenance-open`, then allow incoming traffic
to the new server. The original project is not modified.

## Proxmox

The helper runs as root on the Proxmox host. It stops writes before `vzdump`,
checks that a new backup exists in the selected storage, verifies the database
schema and checks service readiness. With external MariaDB, after stopping
writes, create a separate consistent database backup, verify its restoration
in an isolated database and specify its path on the host. Stop other writers to
that database for the whole operation. The LXC backup does not include the
external database. Additional mount points and non-standard storage paths
block automatic updates until a separate backup plan is prepared.

The operation journal is at `/var/lib/rokat-update/ct-<CTID>-operation.json`.
A completed operation is saved beside it in `ct-<CTID>-last-operation.json`,
including versions, result and a reference to `vzdump` if a backup was created.
Running the command again for the same CTID completes an interrupted journal rename
if it already contains a successful result.
If a failure occurs after switching starts, access remains closed. Check the journal
and LXC backup; restore the corresponding external database backup separately if
applicable. After recovery, verify the data and application version.
For a release supporting the maintenance gate, if maintenance must be cleared,
run `/usr/local/sbin/rokat-update-container maintenance-leave` inside the container.
It starts the services, checks their readiness and opens access. Delete the journal
on the host only after verifying the result. Restored backups intentionally
contain maintenance markers.
