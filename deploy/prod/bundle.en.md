# Docker Compose from a release bundle

**English** · [Русский](bundle.md) · [Single-file installation](README.en.md)

The bundle contains Compose files and scripts for installation, backups and updates.
It requires Linux x64, Docker Engine, Docker Compose 2.24+, Python 3, OpenSSL and `flock`.

## Preparation

Download `Rokat-server-*-linux-x64-compose.tar.gz` from [GitHub Releases](https://github.com/rokat-project/rokat-server/releases/latest)
into an empty directory. Extract the bundle and run `load-images.sh` to check its files
and pull the server and SFU images for that release from GHCR.

```bash
sudo install -d -o root -g root -m 755 /srv/rokat/releases
sudo tar --no-same-owner -xzf Rokat-server-*-linux-x64-compose.tar.gz -C /srv/rokat/releases
cd /srv/rokat/releases/Rokat-server-*-linux-x64-compose
sudo bash prod/load-images.sh
```

## Configuration

Choose one connection method and run the corresponding `init.sh` command.
The default database is SQLite. For MariaDB, add `--database-provider mariadb` to
the command. The script creates the passwords and selects the Compose file.

### Domain with Caddy

Enter your domain and replace `PUBLIC_IPV4` with the public IPv4 receiving UDP traffic.
This example uses Caddy at `192.168.1.152` and Docker at `192.168.1.48`.

```bash
sudo bash prod/init.sh --config-dir /srv/rokat/config \
  --public-url https://chat.example.com --node-ip PUBLIC_IPV4 \
  --trusted-proxy 192.168.1.152 --http-bind-ip 192.168.1.48
```

[Set up Caddy and port forwarding](network.en.md#domain-with-caddy).
If Caddy runs directly on the Docker host, omit `--http-bind-ip` and set
`--trusted-proxy` to the proxy IP seen by the container.

[Continue to startup](#first-sign-in)

### Public IPv4 with Noise

Enter the server's public IPv4 and [forward the ports](network.en.md#public-ipv4-with-noise).

```bash
sudo bash prod/init.sh --config-dir /srv/rokat/config \
  --public-url http://PUBLIC_IPV4:5080
```

## First sign-in

```bash
sudo bash prod/operations.sh --config-dir /srv/rokat/config up
sudo bash prod/operations.sh --config-dir /srv/rokat/config show-setup-password
```

Add the address from `--public-url` in the Rokat client and enter the setup password.
The first profile becomes the server owner. After setup the server sends one anonymous
installation event to rokat.net. You can enable directory listing separately in Rokat Network.

## Adopt a running SQLite project

If you already run a single-file Compose project, extract the bundle matching its
images and run these commands from the release directory.

```bash
sudo bash prod/load-images.sh
sudo bash prod/init.sh --config-dir /srv/rokat/config --from-compose
sudo bash prod/operations.sh --config-dir /srv/rokat/config status
```

For a project name other than `rokat`, add `--project-name NAME` to `init.sh`.
Use the resulting configuration directory for maintenance. Back up the database
together with server files, configuration and secrets.

[Updates and recovery](updates.en.md)
