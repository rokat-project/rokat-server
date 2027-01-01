# Rokat with a single Docker Compose file

**English** · [Русский](README.md) · [Release bundle with scripts](bundle.en.md) · [Proxmox LXC](../proxmox/README.en.md)

Requirements are Linux x64, Docker Engine and Docker Compose 2.24+. Choose one database and one connection method.

## Quick start

### SQLite

Save [compose.yaml](compose.yaml) in an empty directory. SQLite is built into the server.
Continue with [Caddy](#domain-with-caddy) or [Noise](#public-ipv4-with-noise).

### MariaDB

Save [compose.mariadb.yaml](compose.mariadb.yaml) **as `compose.yaml`** in an empty directory.
MariaDB runs in its own container. Create the passwords once as root in that directory.

```bash
(
  set -e
  umask 077
  mkdir -m 700 secrets
  openssl rand -hex 36 > secrets/mariadb-root-password
  openssl rand -hex 36 > secrets/mariadb-password
  chown 1654:1654 secrets/mariadb-password
)
```

## Domain with Caddy

In this example Caddy runs at `192.168.1.152` and the Docker host at `192.168.1.48`.
Under `rokat-server.environment`, enter your domain, replace `PUBLIC_IPV4` with
the public IPv4 receiving UDP traffic, and enter Caddy's LAN address.

```yaml
Rokat__PublicServerUrl: https://chat.example.com
Rokat__MediaIp: PUBLIC_IPV4
Rokat__TrustedProxyIp: 192.168.1.152
```

Under `ports`, replace the TCP line with `"192.168.1.48:5080:8080/tcp"`.
Allow only Caddy to reach TCP 5080. Add your domain and Docker host address to the Caddyfile.

```caddy
chat.example.com {
    reverse_proxy 192.168.1.48:5080
}
```

- Forward TCP 80 and 443 to Caddy.
- Forward UDP 7882, 3478 and 30000–30049 to the Docker host.

For [Caddy on the Docker host](network.en.md#caddy-on-the-docker-host), keep the `127.0.0.1` binding and check the proxy IP.

[Start the server and get the setup password](#first-sign-in)

## Public IPv4 with Noise

Under `rokat-server.environment`, replace the three Caddy settings with one line
containing your public IPv4. Media uses the same IP.

```yaml
Rokat__PublicServerUrl: http://PUBLIC_IPV4:5080
```

Under `ports`, replace the TCP line with `"5080:8080/tcp"`.
Forward TCP 5080 and UDP 7882, 3478 and 30000–30049 to the Docker host.

## First sign-in

Run these commands in the directory containing `compose.yaml`.

```bash
docker compose up -d --wait
docker compose exec -T --user 1654:1654 rokat-server cat /data/secrets/setup-password
```

Add the address from `Rokat__PublicServerUrl` in the Rokat client and enter the
setup password. The first profile becomes the server owner.

After setup the server sends one anonymous installation event to rokat.net.
You can enable directory listing separately in Rokat Network.

[Networking, NAT and TURN](network.en.md) · [Updates and recovery](updates.en.md)
