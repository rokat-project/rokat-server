# ![Rokat Server](.github/readme/cover.svg)

<p align="center">
  <strong>A free Rokat server for your community</strong><br>
  Host it on your own hardware or a VPS. Manage your server directly from the Rokat client.
</p>

<p align="center"><strong>🇬🇧 English</strong> · <a href="README.ru.md">🇷🇺 Русский</a></p>

<p align="center">
  <a href="#installation"><img src=".github/readme/showcase/install.en.svg" alt="Install server" height="34"></a>&nbsp;
  <a href="https://app.lava.top/xralex?tabId=donate"><img src=".github/readme/support.en.svg" alt="Support Rokat" height="34"></a>
  <br><sub><a href="https://github.com/rokat-project/rokat-server/releases/latest"><b>Download</b></a> · <a href="https://github.com/rokat-project/rokat-server/releases">Releases</a> · <a href="#reporting-a-bug">Report a bug</a></sub>
  <br><sub>Rokat is funded entirely by donations. Thank you for your support!</sub>
</p>

## Features

- **Channels** Text chats, forums, permanent and temporary voice rooms
- **Voice and streaming** SFU forwards voice, video and screen sharing without transcoding. STUN and TURN for direct and relayed connections
- **Access** Roles, individual channel permissions, server password and invite links
- **Moderation** Bans, filters for spam, blocked words and mass mentions, event logs
- **Data storage** SQLite or MariaDB, shared file storage quotas, upload limits and message retention periods
- **Integrations** [Bots](https://github.com/rokat-project/rokat-contracts/blob/master/schemas/bot/bots.yaml) and webhooks with separate permissions
- **Independence** Every server operates independently. Owners can choose whether to list their server in the Rokat Network directory

<table>
  <tr>
    <td width="50%" align="center"><a href=".github/readme/showcase/roles.png"><img src=".github/readme/showcase/roles.png" alt="Configure server role permissions" width="100%"></a><br><b>Roles and permissions</b></td>
    <td width="50%" align="center"><a href=".github/readme/showcase/invites.png"><img src=".github/readme/showcase/invites.png" alt="Configure server invites and connections" width="100%"></a><br><b>Invites</b></td>
  </tr>
  <tr>
    <td align="center"><a href=".github/readme/showcase/retention.png"><img src=".github/readme/showcase/retention.png" alt="Configure server data retention periods" width="100%"></a><br><b>Data storage</b></td>
    <td align="center"><a href=".github/readme/showcase/bots.png"><img src=".github/readme/showcase/bots.png" alt="Configure bot permissions" width="100%"></a><br><b>Integrations</b></td>
  </tr>
</table>

## Installation

Choose one guide. Each guide covers starting the server and SFU and retrieving the setup password.

| Method | When to use it |
| --- | --- |
| [Single-file Docker Compose](deploy/prod/README.en.md) | To run `docker compose up -d` with a file for SQLite or MariaDB. |
| [Docker Compose release bundle](deploy/prod/bundle.en.md) | To install a specific release with backup and update scripts. |
| [Proxmox LXC](deploy/proxmox/README.en.md) | To install in a Debian 13 container on Proxmox VE. |

Docker installations require Linux x64, Docker Engine and Compose 2.24+.

### Network

- [Domain with Caddy](deploy/prod/network.en.md#domain-with-caddy) — enter the domain, public IPv4 for media and proxy IP. Caddy handles HTTPS and incoming webhooks.
- [Public IPv4 with Noise](deploy/prod/network.en.md#public-ipv4-with-noise) — enter the IP in the server URL. Clients connect directly.

In both modes, bots use the main server address and media flows directly to the server over UDP.

### First sign-in

Add the server in the [Rokat client](https://github.com/rokat-project/rokat-client/blob/master/README.md)
and enter the setup password. Your profile becomes the server owner.
Set the server name, configure access and send members an invite from the server settings.

## Data and maintenance

Channel history and shared files are stored on your server. Direct message history stays on the participants' devices; the server temporarily stores encrypted messages until delivery is confirmed or for up to seven days

The server owner initiates updates.

[Backup, updates and recovery](deploy/prod/updates.en.md)

## Reporting a bug

Check [GitHub Issues](https://github.com/rokat-project/rokat-server/issues). Add to an existing report or [open a new issue](https://github.com/rokat-project/rokat-server/issues/new)

<details>
<summary>What to include in a bug report</summary>

1. A brief description of the problem
2. Server and client versions, OS, installation method and database type
3. Steps to reproduce the problem and how often it occurs
4. Expected and actual results, including the exact error message
5. Relevant server or SFU logs

</details>

## Acknowledgements

Thank you to everyone who builds and maintains the open source libraries behind Rokat!

<details>
<summary><strong>Server libraries</strong></summary>

<p align="center">
  <img src=".github/readme/open-source.svg" width="100%" alt="Rokat ♥ Open Source">
</p>

<table>
  <tr><th colspan="2">Connections and data storage</th></tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/dotnet/aspnetcore"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>ASP.NET Core</strong></a><br><sub>HTTP API and SignalR</sub></td>
    <td width="480" align="center"><a href="https://www.nuget.org/packages/System.IdentityModel.Tokens.Jwt"><strong>IdentityModel (JWT)</strong></a><br><sub>Access tokens</sub></td>
  </tr>
  <tr>
    <td width="480" align="center"><a href="https://www.nuget.org/packages/Microsoft.EntityFrameworkCore.Sqlite"><img src="https://raw.githubusercontent.com/dotnet/efcore/HEAD/logo/ef-logo.png" alt="" height="40"><br><strong>EF Core SQLite</strong></a><br><sub>SQLite storage</sub></td>
    <td width="480" align="center"><a href="https://github.com/microting/Pomelo.EntityFrameworkCore.MySql"><img src="https://raw.githubusercontent.com/microting/Pomelo.EntityFrameworkCore.MySql/HEAD/icon.png" alt="" height="40"><br><strong>Microting EF Core MySQL</strong></a><br><sub>MariaDB support</sub></td>
  </tr>
  <tr>
    <td colspan="2" width="960" align="center"><a href="https://github.com/pion"><img src="https://github.com/pion.png?size=64" alt="" height="40"><br><strong>Pion (WebRTC, TURN)</strong></a><br><sub>Voice and video relay</sub></td>
  </tr>
  <tr><th colspan="2">Messages and files</th></tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/xoofx/markdig"><img src="https://raw.githubusercontent.com/xoofx/markdig/HEAD/img/markdig.png" alt="" height="40"><br><strong>Markdig</strong></a><br><sub>Markdown parsing</sub></td>
    <td width="480" align="center"><a href="https://github.com/AngleSharp/AngleSharp"><img src="https://raw.githubusercontent.com/AngleSharp/AngleSharp/HEAD/logo.png" alt="" height="40"><br><strong>AngleSharp</strong></a><br><sub>Link previews</sub></td>
  </tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/tusdotnet/tusdotnet"><img src="https://raw.githubusercontent.com/tusdotnet/tusdotnet/HEAD/icon.png" alt="" height="40"><br><strong>tusdotnet</strong></a><br><sub>Resumable uploads</sub></td>
    <td width="480" align="center"><a href="https://github.com/adamhathcock/sharpcompress"><strong>SharpCompress</strong></a><br><sub>Reading archives</sub></td>
  </tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/dotnet/SkiaSharp"><img src="https://raw.githubusercontent.com/dotnet/SkiaSharp/HEAD/images/nuget.png" alt="" height="40"><br><strong>SkiaSharp</strong></a><br><sub>Avatars and banners</sub></td>
    <td width="480" align="center"><a href="https://ffmpeg.org/"><img src="https://github.com/FFmpeg.png?size=64" alt="" height="40"><br><strong>FFmpeg</strong></a><br><sub>Thumbnails and animations</sub></td>
  </tr>
  <tr><th colspan="2">Reliability and diagnostics</th></tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/App-vNext/Polly"><img src="https://raw.githubusercontent.com/App-vNext/Polly/HEAD/Polly-Logo.png" alt="" height="40"><br><strong>Polly</strong></a><br><sub>Retries and timeouts</sub></td>
    <td width="480" align="center"><a href="https://serilog.net/"><img src="https://raw.githubusercontent.com/serilog/serilog/HEAD/assets/icon.png" alt="" height="40"><br><strong>Serilog</strong></a><br><sub>Server logs</sub></td>
  </tr>
</table>

<p align="center"><sub><a href="THIRD-PARTY-NOTICES.txt">Third-party licenses and notices</a></sub></p>

</details>

---

<p align="center">
  <a href="https://github.com/rokat-project/rokat-client/blob/master/README.md"><img src=".github/readme/showcase/client.en.svg" alt="Rokat client" height="34"></a>
  <a href="https://rokat.net/wiki.html?lang=en"><img src=".github/readme/showcase/wiki.en.svg" alt="Documentation" height="34"></a>
  <a href="https://rokat.net/?lang=en"><img src=".github/readme/showcase/site.en.svg" alt="Rokat.net" height="34"></a>
</p>
<p align="center"><a href="LICENSE">Rokat License</a>
</p>
