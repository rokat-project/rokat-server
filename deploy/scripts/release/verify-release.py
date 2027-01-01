#!/usr/bin/env python3
"""Verify Rokat release metadata and artifacts before a privileged deployment."""

import argparse
import base64
import binascii
import contextlib
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

SITE = "https://rokat.net/updates/stable/rokat-server.json"
API = "https://api.github.com/repos/rokat-project/rokat-server/releases/latest"
RELEASE = "https://github.com/rokat-project/rokat-server/releases"
KEYS = Path("/etc/rokat/release-keys")
# Stamped only into packaged verifiers from the publisher's public SPKI set.
EMBEDDED_KEYS = {}
MAX_METADATA = 1024 * 1024
MAX_ARTIFACT = 2 * 1024**3
SKEW = dt.timedelta(minutes=5)
TTL = dt.timedelta(hours=12)
STABLE = re.compile(r"(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})")
SEMVER = re.compile(
    r"(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})"
    r"(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?"
)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate JSON property")
        result[key] = value
    return result


def parse_json(data):
    # Match the JSON reader's depth limit before invoking the recursive decoder.
    depth, quoted, escaped = 0, False, False
    for byte in data:
        if quoted:
            if escaped:
                escaped = False
            elif byte == 92:
                escaped = True
            elif byte == 34:
                quoted = False
        elif byte == 34:
            quoted = True
        elif byte in (91, 123):
            depth += 1
            require(depth <= 64, "JSON nesting is too deep")
        elif byte in (93, 125):
            depth -= 1
    try:
        return json.loads(data.decode("utf-8"), object_pairs_hook=unique_object,
                          parse_constant=lambda _: require(False, "Invalid JSON number"))
    except RecursionError as exc:
        raise ValueError("JSON nesting is too deep") from exc


def properties(value, expected):
    require(isinstance(value, dict) and set(value) == set(expected), "Unexpected or missing JSON properties")


def decode_base64(value):
    require(isinstance(value, str) and 0 < len(value) <= MAX_METADATA, "Invalid Base64 length")
    try:
        decoded = base64.b64decode(value, validate=True)
    except (ValueError, binascii.Error) as exc:
        raise ValueError("Invalid Base64 encoding") from exc
    require(base64.b64encode(decoded).decode("ascii") == value, "Non-canonical Base64 encoding")
    return decoded


def utc(value):
    require(isinstance(value, str) and value.endswith("Z"), "Expected a UTC timestamp")
    parsed = dt.datetime.fromisoformat(value[:-1] + "+00:00")
    require(parsed.utcoffset() == dt.timedelta(0), "Expected a UTC timestamp")
    return parsed


def semver(value):
    require(isinstance(value, str), "Invalid version")
    match = SEMVER.fullmatch(value)
    require(match is not None, "Invalid semantic version")
    if match[4]:
        require(all(not (part.isdigit() and len(part) > 1 and part.startswith("0"))
                    for part in match[4].split(".")), "Invalid prerelease version")
    return tuple(map(int, match.group(1, 2, 3)))


def trusted_key(directory, key_id, owner):
    require(isinstance(key_id, str) and re.fullmatch(r"[0-9a-f]{64}", key_id),
            "Invalid signing key ID")
    directory = Path(directory)
    if directory == KEYS:
        for parent in directory.parents:
            info = parent.lstat()
            require(stat.S_ISDIR(info.st_mode) and info.st_uid == owner and not info.st_mode & 0o022,
                    "The release key directory has an untrusted parent")
    info = directory.lstat()
    require(os.name == "posix" or directory != KEYS, "Release verification requires a POSIX host")
    protected = os.name != "posix" and directory != KEYS
    require(stat.S_ISDIR(info.st_mode) and (protected or (info.st_uid == owner and not info.st_mode & 0o022)),
            "The release key directory must be protected and owned by the trusted user")
    key = directory / (key_id + ".pem")
    info = key.lstat()
    require(stat.S_ISREG(info.st_mode) and (protected or (info.st_uid == owner and not info.st_mode & 0o022))
            and info.st_size <= 65536, "The release key must be a protected regular file")
    result = subprocess.run(["openssl", "rsa", "-pubin", "-in", str(key), "-pubout",
                             "-outform", "DER"], capture_output=True, timeout=10, check=True)
    require(hashlib.sha256(result.stdout).hexdigest() == key_id, "Release key ID mismatch")
    detail = subprocess.run(["openssl", "rsa", "-pubin", "-in", str(key), "-text", "-noout"],
                            capture_output=True, timeout=10, check=True).stdout
    bits = re.search(rb"Public-Key: \(([0-9]+) bit\)", detail)
    require(bits is not None and int(bits[1]) >= 3072, "RSA release key must be at least 3072 bits")
    return key


def system_keys_present():
    # Absence enables the packaged anchors. A symlink, writable parent or
    # malformed/empty operator key store is never treated as absence.
    require(os.name == "posix", "Release verification requires a POSIX host")
    for path in (*reversed(KEYS.parents), KEYS):
        try:
            info = path.lstat()
        except FileNotFoundError:
            return False
        require(stat.S_ISDIR(info.st_mode) and info.st_uid == 0 and not info.st_mode & 0o022,
                "The system release key directory must be protected and owned by root")
    return True


def verification_key(keys, key_id, owner, temp):
    if keys is not None:
        return trusted_key(keys, key_id, owner)
    if system_keys_present():
        return trusted_key(KEYS, key_id, 0)
    require(isinstance(key_id, str) and re.fullmatch(r"[0-9a-f]{64}", key_id),
            "Invalid signing key ID")
    require(key_id in EMBEDDED_KEYS, "Release signing key is not trusted")
    der = decode_base64(EMBEDDED_KEYS[key_id])
    require(hashlib.sha256(der).hexdigest() == key_id, "Bundled release key ID mismatch")
    # Only a compile-time public key is materialized, never data from the manifest.
    key = temp / "release-public.pem"
    with key.open("xb") as stream:
        key.chmod(0o600)
        stream.write(b"-----BEGIN PUBLIC KEY-----\n")
        encoded = base64.b64encode(der)
        for start in range(0, len(encoded), 64):
            stream.write(encoded[start:start + 64] + b"\n")
        stream.write(b"-----END PUBLIC KEY-----\n")
    return key


def verify(envelope, keys=None, owner=0, now=None):
    now = now or dt.datetime.now(dt.timezone.utc)
    properties(envelope, ("payload", "signature"))
    payload = decode_base64(envelope["payload"])
    signature = decode_base64(envelope["signature"])
    require(0 < len(payload) <= MAX_METADATA and 0 < len(signature) <= 8192,
            "Invalid signed envelope size")
    body = parse_json(payload)
    properties(body, ("schemaVersion", "product", "channel", "version", "tag", "revision", "publishedAt",
                      "page", "notes", "keyId", "assets", "server"))
    with tempfile.TemporaryDirectory(prefix="rokat-verify-") as directory:
        key = verification_key(keys, body.get("keyId"), owner, Path(directory))
        payload_file, sig_file = Path(directory) / "payload", Path(directory) / "signature"
        payload_file.write_bytes(payload)
        sig_file.write_bytes(signature)
        result = subprocess.run(["openssl", "dgst", "-sha256", "-verify", str(key),
                                 "-signature", str(sig_file), str(payload_file)],
                                capture_output=True, timeout=10)
        require(result.returncode == 0, "Invalid release signature")
    require(type(body.get("schemaVersion")) is int and body["schemaVersion"] == 1 and body.get("product") == "rokat-server"
            and body.get("channel") == "stable", "Unsupported release manifest")
    version = body.get("version")
    require(isinstance(version, str) and STABLE.fullmatch(version), "Expected a stable version")
    require(body.get("tag") == "v" + version, "Release tag mismatch")
    revision = body.get("revision")
    require(isinstance(revision, str) and re.fullmatch(r"[0-9a-f]{40}", revision),
            "Invalid release revision")
    require(utc(body.get("publishedAt")) <= now + SKEW, "Release publication is in the future")
    require(body.get("page") == f"{RELEASE}/tag/v{version}", "Invalid release page")
    require(isinstance(body.get("notes"), str) and len(body["notes"].encode("utf-16-le")) // 2 <= 65536,
            "Invalid release notes")
    assets = body.get("assets")
    require(isinstance(assets, list) and len(assets) == 3, "Incomplete release assets")
    names = {
        "native": f"Rokat-server-{version}-{revision[:7]}-linux-x64.tar.gz",
        "compose": f"Rokat-server-{version}-{revision[:12]}-linux-x64-compose.tar.gz",
        "proxmox": "rokat-proxmox.sh",
    }
    seen = set()
    for asset in assets:
        properties(asset, ("kind", "os", "architecture", "name", "url", "size", "sha256"))
        kind = asset.get("kind")
        require(isinstance(kind, str) and kind in names and kind not in seen,
                "Unexpected or duplicate release asset")
        seen.add(kind)
        name = names[kind]
        require(asset.get("name") == name and asset.get("os") == "linux"
                and asset.get("architecture") == "x64"
                and asset.get("url") == f"{RELEASE}/download/v{version}/{name}",
                "Invalid release asset identity")
        require(type(asset.get("size")) is int and 0 < asset["size"] <= MAX_ARTIFACT,
                "Invalid release asset size")
        require(isinstance(asset.get("sha256"), str) and re.fullmatch(r"[0-9a-f]{64}", asset["sha256"]),
                "Invalid release asset SHA-256")
    server = body.get("server")
    properties(server, ("databaseSchemaVersion", "serverImage", "sfuImage"))
    target = server.get("databaseSchemaVersion")
    require(type(target) is int and 0 < target < 10**9, "Invalid database schema version")
    for key_name, image in (("serverImage", "rokat-server"), ("sfuImage", "rokat-sfu")):
        value = server.get(key_name)
        require(isinstance(value, str) and re.fullmatch(
            rf"ghcr\.io/rokat-project/{image}@sha256:[0-9a-f]{{64}}", value), "Invalid pinned image")
    return body


class SafeRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, message, headers, new_url):
        require(allowed_url(new_url, redirected=True), "Unsafe download redirect")
        original = urllib.parse.urlsplit(request.full_url).hostname
        destination = urllib.parse.urlsplit(new_url).hostname
        if original in ("rokat.net", "api.github.com"):
            require(destination == original, "Release source redirected to a different host")
        else:
            require(destination not in ("rokat.net", "api.github.com"), "Invalid GitHub asset redirect")
        return super().redirect_request(request, fp, code, message, headers, new_url)


def allowed_url(url, redirected=False):
    parts = urllib.parse.urlsplit(url)
    hosts = {"rokat.net", "api.github.com", "github.com"}
    if redirected:
        hosts.update({"release-assets.githubusercontent.com", "objects.githubusercontent.com",
                      "github-releases.githubusercontent.com"})
    return (parts.scheme == "https" and parts.hostname in hosts and parts.port in (None, 443)
            and parts.username is None and parts.password is None and not parts.fragment)


def open_url(url):
    require(allowed_url(url), "Unexpected download URL")
    request = urllib.request.Request(url, headers={"User-Agent": "Rokat-Server-Update/1",
                                                   "Accept": "application/json, */*"})
    return urllib.request.build_opener(SafeRedirect()).open(request, timeout=20)


def read_url(url, raw=False):
    started = time.monotonic()
    data = bytearray()
    with open_url(url) as response:
        read = getattr(response, "read1", response.read)
        while chunk := read(65536):
            data.extend(chunk)
            require(len(data) <= MAX_METADATA and time.monotonic() - started <= 120,
                    "Release metadata exceeds its size or time limit")
    return bytes(data) if raw else parse_json(bytes(data))


def github_envelope():
    release = read_url(API)
    require(isinstance(release, dict) and release.get("draft") is False and release.get("prerelease") is False,
            "GitHub did not return a stable release")
    tag = release.get("tag_name")
    require(isinstance(tag, str) and tag.startswith("v") and STABLE.fullmatch(tag[1:])
            and all(int(part) <= 2147483647 for part in tag[1:].split("."))
            and release.get("html_url") == f"{RELEASE}/tag/{tag}",
            "Invalid GitHub release tag")
    assets = release.get("assets")
    require(isinstance(assets, list), "Invalid GitHub assets")
    files = {}
    for asset in assets:
        require(isinstance(asset, dict) and isinstance(asset.get("name"), str), "Invalid GitHub asset name")
        name = asset["name"]
        if name not in ("rokat-release.json", "rokat-proxmox.sh") and not name.endswith((".zip", ".tar.gz")):
            continue
        digest, size = asset.get("digest"), asset.get("size")
        require(name not in files and asset.get("state") == "uploaded"
                and asset.get("browser_download_url") == f"{RELEASE}/download/{tag}/{name}"
                and isinstance(digest, str) and re.fullmatch(r"sha256:[0-9a-f]{64}", digest)
                and type(size) is int and 0 < size <= MAX_ARTIFACT, "Invalid or duplicate GitHub asset")
        files[name] = (size, digest[7:])
    require("rokat-release.json" in files and files["rokat-release.json"][0] <= MAX_METADATA,
            "Missing or oversized GitHub manifest")
    raw = read_url(f"{RELEASE}/download/{tag}/rokat-release.json", raw=True)
    require(files["rokat-release.json"] == (len(raw), hashlib.sha256(raw).hexdigest()),
            "GitHub manifest hash or length mismatch")
    return tag, parse_json(raw), files


def atomic_write(path, data):
    path = Path(path)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
        temporary = Path(file.name)
        try:
            file.write(data)
            file.flush()
            os.fsync(file.fileno())
        except BaseException:
            temporary.unlink(missing_ok=True)
            raise
    try:
        os.replace(temporary, path)
        sync_directory(path.parent)
    finally:
        temporary.unlink(missing_ok=True)


def sync_directory(path):
    if os.name == "posix":
        descriptor = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)


@contextlib.contextmanager
def state_lock(state):
    if not state or os.name != "posix":
        yield
        return
    import fcntl
    descriptor = os.open(str(state) + ".lock", os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    try:
        require(stat.S_ISREG(os.fstat(descriptor).st_mode), "Invalid update state lock")
        fcntl.flock(descriptor, fcntl.LOCK_EX)
        yield
    finally:
        os.close(descriptor)


def fetch(output, state, keys=None, owner=0):
    with state_lock(state):
        return fetch_locked(output, state, keys, owner)


def fetch_locked(output, state, keys, owner):
    now = dt.datetime.now(dt.timezone.utc)
    previous = None
    if state and Path(state).exists():
        previous = parse_json(Path(state).read_bytes())
        require(isinstance(previous, dict) and isinstance(previous.get("version"), str)
                and STABLE.fullmatch(previous["version"])
                and isinstance(previous.get("revision"), str)
                and re.fullmatch(r"[0-9a-f]{40}", previous["revision"])
                and isinstance(previous.get("manifestSha256"), str)
                and re.fullmatch(r"[0-9a-f]{64}", previous["manifestSha256"]), "Invalid update state")
        utc(previous.get("publishedAt"))

    def accept(envelope, tag=None):
        body = verify(envelope, keys, owner, now)
        require(tag is None or body["tag"] == tag, "GitHub tag and signed release differ")
        if previous:
            old, new = semver(previous["version"]), semver(body["version"])
            digest = hashlib.sha256(base64.b64decode(envelope["payload"], validate=True)).hexdigest()
            require(utc(body["publishedAt"]) >= utc(previous["publishedAt"]),
                    "Release publication time moved backwards")
            require(new >= old and (new != old or (previous["revision"] == body["revision"]
                    and previous["manifestSha256"] == digest)),
                    "Release rollback or replacement was rejected")
        return body

    try:
        pointer = read_url(SITE)
        properties(pointer, ("checkedAt", "expiresAt", "manifest"))
        checked, expires = utc(pointer.get("checkedAt")), utc(pointer.get("expiresAt"))
        require(checked <= now + SKEW and checked < expires <= checked + TTL and now < expires,
                "The site release pointer has expired or is invalid")
        envelope = pointer.get("manifest")
        body = accept(envelope)
        require(utc(body["publishedAt"]) <= checked + SKEW, "Release postdates site verification")
    except (OSError, ValueError, TypeError, AttributeError, subprocess.SubprocessError) as site_error:
        try:
            tag, envelope, files = github_envelope()
            body = accept(envelope, tag)
            require(len(files) == len(body["assets"]) + 1 and all(
                files.get(asset["name"]) == (asset["size"], asset["sha256"]) for asset in body["assets"]),
                "GitHub assets and signed manifest disagree")
        except (OSError, ValueError, TypeError, AttributeError, subprocess.SubprocessError) as github_error:
            raise ValueError(f"Neither release source could be verified (site: {site_error}; GitHub: {github_error})") from github_error
    atomic_write(output, json.dumps(envelope, separators=(",", ":")).encode())
    if state:
        digest = hashlib.sha256(base64.b64decode(envelope["payload"], validate=True)).hexdigest()
        atomic_write(state, json.dumps({"version": body["version"], "revision": body["revision"], "publishedAt": body["publishedAt"],
                                        "manifestSha256": digest}).encode())
    return body


def download(body, kind, output):
    asset = next(a for a in body["assets"] if a["kind"] == kind)
    digest, count, started = hashlib.sha256(), 0, time.monotonic()
    path = Path(output)
    if path.exists() or path.is_symlink():
        info = path.lstat()
        require(stat.S_ISREG(info.st_mode) and info.st_size == asset["size"],
                "Existing artifact is not a matching regular file")
        with path.open("rb") as file:
            while chunk := file.read(1024 * 1024):
                digest.update(chunk)
        require(digest.hexdigest() == asset["sha256"], "Existing artifact has an invalid SHA-256")
        return
    created = False
    try:
        with open_url(asset["url"]) as response, path.open("xb") as file:
            created = True
            read = getattr(response, "read1", response.read)
            while chunk := read(1024 * 1024):
                count += len(chunk)
                require(count <= asset["size"] and time.monotonic() - started <= 1800,
                        "Artifact exceeds its signed size or download deadline")
                digest.update(chunk)
                file.write(chunk)
        require(count == asset["size"] and digest.hexdigest() == asset["sha256"],
                "Artifact size or SHA-256 mismatch")
    except BaseException:
        if created:
            path.unlink(missing_ok=True)
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keys", type=Path, help="Use only this protected key directory instead of default trust")
    commands = parser.add_subparsers(dest="command", required=True)
    cmd = commands.add_parser("fetch")
    cmd.add_argument("--output", required=True, type=Path)
    state = cmd.add_mutually_exclusive_group(required=True)
    state.add_argument("--state", type=Path, help="Remember the last verified release for this installation")
    state.add_argument("--no-state", action="store_true", help="Verify without reading or saving release history")
    cmd = commands.add_parser("fields")
    cmd.add_argument("envelope", type=Path)
    cmd = commands.add_parser("download")
    cmd.add_argument("envelope", type=Path)
    cmd.add_argument("kind", choices=("native", "compose", "proxmox"))
    cmd.add_argument("output", type=Path)
    cmd = commands.add_parser("asset")
    cmd.add_argument("envelope", type=Path)
    cmd.add_argument("kind", choices=("native", "compose", "proxmox"))
    cmd = commands.add_parser("match")
    cmd.add_argument("envelope", type=Path)
    cmd.add_argument("version")
    cmd.add_argument("revision")
    cmd.add_argument("schema", type=int)
    cmd = commands.add_parser("is-newer")
    cmd.add_argument("envelope", type=Path)
    cmd.add_argument("installed")
    args = parser.parse_args()
    owner = 0 if args.keys in (None, KEYS) else getattr(os, "geteuid", lambda: 0)()
    if args.command == "fetch":
        fetch(args.output, args.state, args.keys, owner)
        return
    require(args.envelope.stat().st_size <= MAX_METADATA, "Release envelope is too large")
    body = verify(parse_json(args.envelope.read_bytes()), args.keys, owner)
    if args.command == "match":
        require(body["version"] == args.version and body["revision"] == args.revision
                and body["server"]["databaseSchemaVersion"] == args.schema,
                "The bundle does not match the signed release")
    elif args.command == "is-newer":
        candidate, installed = semver(body["version"]), semver(args.installed)
        if candidate < installed or (candidate == installed and "-" not in args.installed.split("+", 1)[0]):
            sys.exit(3)
    elif args.command == "asset":
        asset = next(a for a in body["assets"] if a["kind"] == args.kind)
        print("\t".join((asset["name"], str(asset["size"]), asset["sha256"])))
    elif args.command == "download":
        download(body, args.kind, args.output)
    else:
        server = body["server"]
        print("\t".join((body["version"], str(server["databaseSchemaVersion"]),
                         server["serverImage"], server["sfuImage"])))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, subprocess.SubprocessError) as error:
        print(f"Release verification failed: {error}", file=sys.stderr)
        sys.exit(1)
