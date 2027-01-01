# Server connectivity

**English** · [Русский](network.md)

Choose [a domain with Caddy](#domain-with-caddy) or [a public IPv4 with Noise](#public-ipv4-with-noise).
The examples use `192.168.1.48` for Rokat. Preserve port numbers when forwarding traffic.

## Domain with Caddy

Point the domain at Caddy's public address. Enter the public IPv4 receiving UDP
traffic as the media address. In a single-file Compose installation this is
`Rokat__MediaIp`. If the IP changes, update the value and reapply the configuration.

| External ports | Forward to |
| --- | --- |
| TCP 80 and 443 | Caddy for HTTP redirects, domain validation and HTTPS |
| UDP 7882 | Rokat for SFU media |
| UDP 3478 | Rokat for STUN and TURN |
| UDP 30000–30049 | Rokat for TURN relays |

Caddy manages the [HTTPS certificate](https://caddyserver.com/docs/automatic-https)
and forwards requests to internal HTTP port 5080. The default [reverse_proxy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy)
supports HTTP/1.1 Upgrade and WebSocket. Incoming webhooks use HTTPS.

### Caddy on a separate host

This example uses Caddy at `192.168.1.152`. Enter your domain and Rokat address in the Caddyfile.

```caddy
chat.example.com {
    reverse_proxy 192.168.1.48:5080
}
```

Allow only `192.168.1.152` to reach TCP 5080. Set this IP as the trusted proxy.
For [single-file Compose](README.en.md#domain-with-caddy), select `"192.168.1.48:5080:8080/tcp"`.

### Caddy on the Docker host

When Caddy runs directly on the host, keep `"127.0.0.1:5080:8080/tcp"` and use
`reverse_proxy 127.0.0.1:5080` in the Caddyfile. Set `Rokat__TrustedProxyIp` to
the proxy IP seen by the container. This is usually the Docker gateway. For a
single-file project named `rokat`, find the gateway from the installation directory.

```sh
docker compose create rokat-server
docker network inspect rokat_default --format '{{(index .IPAM.Config 0).Gateway}}'
```

## Public IPv4 with Noise

Enter your public IPv4 in `http://PUBLIC_IPV4:5080`. Clients connect directly over
Noise. Media uses the same IPv4. For [single-file Compose](README.en.md#public-ipv4-with-noise),
select `"5080:8080/tcp"`.

| External ports | Forward to |
| --- | --- |
| TCP 5080 | Rokat for client connections |
| UDP 7882 | Rokat for SFU media |
| UDP 3478 | Rokat for STUN and TURN |
| UDP 30000–30049 | Rokat for TURN relays |

## Internal network

Keep the SFU API (5091), health checks (8081) and MariaDB (3306) internal.
The built-in TURN server routes traffic to the SFU locally.
LAN clients still need to reach the public server and TURN addresses.

## Larger UDP buffers

Use rootful Docker Engine without `userns-remap` and the Compose file and SFU
image from the same release. If the SFU logs show `check net.core.rmem_max`,
uncomment both lines under `rokat-sfu` and run `docker compose up -d --wait`.

```yaml
    user: "0:0"
    cap_add: [NET_ADMIN]
```

The SFU runs as root inside its container and can administer the network shared
with the server. It requests 2 MiB each for media and the TURN listener and
1 MiB per TURN relay. The host limit stays unchanged. If the kernel refuses the request,
the SFU keeps the available buffer. Restarting the SFU interrupts active calls.

## TURN over TLS

To add TCP connectivity to TURN, forward TCP 5349 to the TURN host.
The hostname must point to that host and match its certificate.

### Single-file Compose with the TURN overlay

Save [compose.turn-tls.yaml](compose.turn-tls.yaml) next to `compose.yaml`.
For Noise or a separate Caddy host, set `ROKAT_TURN_TLS_HOST` in the overlay.
Place `cert.pem` and `key.pem` in `turn-tls`, allow UID 1654 to read them and start the project.

```bash
docker compose -f compose.yaml -f compose.turn-tls.yaml up -d --wait
```

### Release bundle

Set the TURN hostname with `--turn-host` during [bundle configuration](bundle.en.md#configuration).
Before startup set `ROKAT_TURN_TLS_PORT=5349` in `/srv/rokat/config/.env`.
Place `cert.pem` and `key.pem` in `/srv/rokat/config/turn-tls` and allow UID 1654 to read them.
