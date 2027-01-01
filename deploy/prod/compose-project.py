"""Bind maintenance to a standard running SQLite project without copying any credentials."""

import ipaddress
import json
import re
import subprocess
import sys
from urllib.parse import urlsplit


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def check_mount(container, path, name, writable):
    mounts = [v for v in container["Mounts"] if v["Destination"] == path]
    require(len(mounts) == 1 and mounts[0].get("Name") == name and mounts[0]["RW"] is writable,
            f"Unexpected volume at {path}.")


def check_volume(project, name):
    volume, = json.loads(docker("volume", "inspect", f"{project}_{name}"))
    labels = volume.get("Labels") or {}
    require(labels.get("com.docker.compose.project") == project and labels.get("com.docker.compose.volume") == name,
            "Unexpected persistent volume ownership.")


def settings(container):
    return dict(entry.split("=", 1) for entry in container["Config"]["Env"])


def inspect(project, ids, server_image, sfu_image):
    require(len(ids) == 2, "Expected only the standard server and SFU containers.")
    containers = json.loads(docker("inspect", *ids))
    services = {c["Config"]["Labels"]["com.docker.compose.service"]: c for c in containers}
    require(set(services) == {"rokat-server", "rokat-sfu"}, "Unexpected Compose services.")
    server, sfu = services["rokat-server"], services["rokat-sfu"]
    for c, image in ((server, server_image), (sfu, sfu_image)):
        require(c["Image"] == image and c["State"]["Health"]["Status"] == "healthy",
                "Both services must be healthy and match the selected release images.")
        check_mount(c, "/run/rokat", f"{project}_rokat-runtime", c is server)
        require(len(c["Mounts"]) == (2 if c is server else 1), "Unexpected mounts.")
        original, = json.loads(docker("image", "inspect", image))
        allowed = {"Rokat__PublicServerUrl", "Rokat__MediaIp", "Rokat__TrustedProxyIp"} if c is server else set()
        require({k: v for k, v in settings(c).items() if k not in allowed} == settings(original),
                "Custom environment settings require a separate maintenance plan.")
    check_mount(server, "/data", f"{project}_rokat-data", True)
    check_volume(project, "rokat-data")
    check_volume(project, "rokat-runtime")
    require(server["Config"]["Cmd"] == ["--compose"] and
            server["Config"]["Entrypoint"] == ["dotnet", "Rokat.Server.dll"] and
            sfu["Config"]["Entrypoint"] == ["/app/compose-sfu"] and
            sfu["HostConfig"]["NetworkMode"] == "container:" + server["Id"], "Unexpected startup configuration.")
    env = settings(server)
    origin = env["Rokat__PublicServerUrl"]
    url = urlsplit(origin)
    proxy = env.get("Rokat__TrustedProxyIp", "")
    media = env.get("Rokat__MediaIp", "")
    if url.scheme == "http":
        require(not proxy and not media and url.port == 5080, "Unexpected Noise configuration.")
        media = url.hostname
    else:
        require(url.scheme == "https" and proxy and media, "Incomplete proxy configuration.")
    require(all(value and not any(ch.isspace() for ch in value) for value in (origin, media, proxy or "-")),
            "Invalid server addresses.")
    ports = server["HostConfig"]["PortBindings"]
    expected = {f"{port}/udp": [("", str(port))] for port in [3478, 7882, *range(30000, 30050)]}
    bind = ""
    if proxy:
        bindings = ports.get("8080/tcp") or []
        require(len(bindings) == 1, "Expected one private HTTP binding for Caddy.")
        bind = bindings[0]["HostIp"]
        if bind != "127.0.0.1":
            address = ipaddress.IPv4Address(bind)
            require(any(address in ipaddress.ip_network(cidr)
                        for cidr in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")),
                    "Caddy requires a loopback or LAN binding.")
    expected["8080/tcp"] = [(bind, "5080")]
    actual = {k: [("" if v["HostIp"] == "0.0.0.0" else v["HostIp"], v["HostPort"]) for v in values]
              for k, values in ports.items()}
    require(actual == expected, "Custom port bindings cannot be adopted automatically.")
    print(origin, media, proxy, bind, sep="\n")


def managed(project, ids, provider, server_image, sfu_image, operation):
    """Never service an unrelated container or let Compose replace a missing database."""
    check_volume(project, "rokat-data")
    if provider == "mariadb":
        check_volume(project, "mariadb-data")
    if not ids:
        return
    expected = {"rokat-server": server_image, "rokat-sfu": sfu_image}
    if provider == "mariadb":
        expected["mariadb"] = None
    for container in json.loads(docker("inspect", *ids)):
        service = container["Config"]["Labels"]["com.docker.compose.service"]
        require(service in expected, "Unexpected or duplicate project service.")
        image = expected.pop(service)
        # A target bundle probes the current database before an upgrade. Recovery can
        # deliberately switch releases while the old instance is behind the gate.
        if image and container["State"]["Running"] and operation not in ("maintenance-check", "recover-up"):
            require(container["Image"] == image, "Running services do not match the selected release.")
        if service == "rokat-server":
            check_mount(container, "/data", f"{project}_rokat-data", True)
        elif service == "mariadb":
            check_mount(container, "/var/lib/mysql", f"{project}_mariadb-data", True)


def main(action, project, *images):
    require(re.fullmatch("[a-z0-9][a-z0-9_-]*", project), "Invalid project name.")
    ids = docker("ps", "-aq", "--filter", f"label=com.docker.compose.project={project}").splitlines()
    if action == "new":
        names = set(docker("volume", "ls", "-q").splitlines())
        require(not ids and not any(f"{project}_{suffix}" in names for suffix in
                                    ("rokat-data", "rokat-runtime", "mariadb-data")),
                "Project already contains containers or volumes.")
    elif action == "managed":
        managed(project, ids, *images)
    elif action == "inspect":
        inspect(project, ids, *images)
    else:
        raise SystemExit("Unknown project operation.")


if __name__ == "__main__":
    try:
        main(*sys.argv[1:])
    except (KeyError, ValueError, TypeError, subprocess.CalledProcessError):
        raise SystemExit("Could not verify the Compose project.") from None
