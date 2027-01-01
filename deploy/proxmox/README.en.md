# Rokat in Proxmox LXC

**English** · [Русский](README.md)

You need an amd64 Proxmox VE host with Python 3.11+ and internet access. The server and SFU are installed in an unprivileged Debian 13 container without Docker.

## Run the wizard from master

Paste this command into the Proxmox node's **Shell** as `root`. It runs the Bash script from `master` on GitHub. The script verifies the launcher's SHA-256 and opens the wizard. The server and SFU come from the signed Stable release.

```bash
(s=$(curl -fsSL https://raw.githubusercontent.com/rokat-project/rokat-server/master/deploy/proxmox/install.sh) && bash -c "$s")
```

<details>
<summary>Verify SHA-256 before running any downloaded code</summary>

```bash
(
  set -e
  f=$(mktemp)
  trap 'rm -f -- "$f"' EXIT
  curl -fsSL --retry 2 https://raw.githubusercontent.com/rokat-project/rokat-server/master/deploy/proxmox/install.py -o "$f"
  echo "bba84a276cc96e8dec550a323f94bfb92d67e215c90ac0e30c60186b78954090  $f" | sha256sum -c -
  python3 -I "$f"
)
```

</details>

## Installation

Select **Install a new container**. Use the arrow keys to navigate, **Enter** to select and **Esc** to go back.

- **Default** uses DHCP, bridge `vmbr0`, a 4 GiB disk on `local-lvm`, templates on `local`, 2 CPU cores, 1 GiB RAM and 512 MiB swap.
- **Advanced** lets you select storage and a bridge on the node, set a static IPv4 and change resources.

Choose a connection mode and fill in the required fields. Leave **Container ID** blank for automatic allocation.
Press **R** to review the settings, then **Y** to install or **Enter** to edit.
The installer raises the host UDP buffer limits to 16 MiB if they are lower.
For plain text prompts, run `export ROKAT_PLAIN=1` before starting the wizard.

### Domain with Caddy

Enter the domain, the public IPv4 for media and Caddy's IP as seen by the LXC.
Forward TCP 80 and 443 to Caddy. In the Caddyfile, point the reverse proxy at
the container's internal HTTP port 5080. [Example Caddyfile](../prod/network.en.md#caddy-on-a-separate-host).

Forward UDP 7882, 3478 and 30000–30049 to the LXC.

### Public IPv4 with Noise

Enter the public IPv4. Clients connect directly to the server.
Forward TCP 5080 and UDP 7882, 3478 and 30000–30049 to the LXC.

## First sign-in

The script displays the CTID of the new container after installation. Substitute it in this command:

```bash
pct exec CTID -- cat /var/lib/rokat/secrets/setup-password
```

Add the server in the Rokat client using the address you specified during installation and enter the setup password. Your profile becomes the server owner.

After the initial setup, a single mandatory anonymized installation event is sent to rokat.net. It contains the version, OS family and architecture, broad CPU and memory categories, database and deployment type, language if available, and setup duration range. The server name, address, profiles and keys are not sent. Delivery is retried after a temporary failure. Listing a server is a separate setting in Rokat Network.

## Updates

Start the wizard again using the same method. Select **Check stable version** to check for a new version or **Update a container** to update. Enter the CTID. The wizard compares the signed Stable release with the version installed in that LXC. When updating to a newer version, it asks for confirmation and backs up the LXC.

Connections are interrupted during the update. An external MariaDB requires a separate database backup. [Updates and recovery](../prod/updates.en.md).
