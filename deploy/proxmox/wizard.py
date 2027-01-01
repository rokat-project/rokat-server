"""Interactive Proxmox screens. Only the parent shell can create or change a CT."""
import curses
import ipaddress
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys
import textwrap


addresses = runpy.run_path(str(Path(__file__).resolve().parent.parent / "prod/public-address.py"))
ENTER = ("\n", "\r", curses.KEY_ENTER)
MENU = [
    ("1", "Install a new container", "Server + SFU"),
    ("2", "Update a container", "Backup and update"),
    ("3", "Check stable version", "Compare versions"),
    ("4", "Roll back", "Previous release"),
    ("5", "Recover interrupted operation", "Before apply"),
    ("0", "Exit", "Shell"),
]


class Terminal:
    def __init__(self, screen, version):
        self.screen = screen
        self.version = version
        self.accent = self.error = curses.A_BOLD
        self.focus = curses.A_REVERSE
        self.muted = curses.A_NORMAL
        if curses.has_colors() and curses.COLOR_PAIRS >= 5 and not os.getenv("NO_COLOR"):
            try:
                try:
                    curses.use_default_colors()
                    background = -1
                except (AttributeError, curses.error):
                    background = curses.COLOR_BLACK
                colors = [(117, background), (231, 62), (249, background), (210, background)] if curses.COLORS >= 256 else [
                    (curses.COLOR_CYAN, background), (curses.COLOR_WHITE, curses.COLOR_BLUE),
                    (curses.COLOR_WHITE, background), (curses.COLOR_RED, background)]
                for index, pair in enumerate(colors, 1):
                    curses.init_pair(index, *pair)
                self.accent, self.focus, self.muted, self.error = map(curses.color_pair, range(1, 5))
            except curses.error:
                pass
        try:
            curses.curs_set(0)
        except curses.error:
            pass

    def line(self, row, text, style=0):
        try:
            self.screen.addnstr(self.top + row, self.left, text, self.width, style)
        except curses.error:
            # The window may have shrunk since the last key event.
            pass

    def frame(self, title, subtitle, height):
        rows, cols = self.screen.getmaxyx()
        self.width = max(1, min(76, cols - 4))
        self.top = max(0, (rows - height) // 2)
        self.left = max(0, (cols - self.width) // 2)
        self.screen.erase()
        if cols < 60 or rows < height:
            self.top = self.left = 0
            self.line(0, f"Resize to 60 x {height} or larger. Esc to cancel.", self.accent)
            return False
        release = ("Stable " + self.version).strip()
        self.line(0, "ROKAT   /   Proxmox VE".ljust(self.width - len(release)) + release, self.accent)
        self.line(1, ("─" if self.screen.encoding.lower().replace("-", "") == "utf8" else "-") * self.width, self.muted)
        self.line(3, title, curses.A_BOLD)
        self.line(4, subtitle, self.muted)
        return True

    def choose(self, title, subtitle, options, selected=None, *, numbered=False):
        pos = next((i for i, row in enumerate(options) if row[0] == selected), 0)
        while True:
            gap = 2 if numbered and self.screen.getmaxyx()[0] >= len(options) * 2 + 9 else 1
            visible = min(len(options), max(4, (self.screen.getmaxyx()[0] - 9) // gap))
            start = max(0, min(pos - visible // 2, len(options) - visible))
            ready = self.frame(title, subtitle, visible * gap + 9)
            if ready:
                for i, (key, label, value) in enumerate(options[start:start + visible], start):
                    prefix = ("> " if i == pos else "  ") + (key + "   " if numbered else "")
                    remaining = self.width - len(prefix + label) - 3
                    if len(value) > remaining:
                        value = value[:remaining - 3] + "..."
                    text = (prefix + label).ljust(self.width - len(value) - 2) + value + "  "
                    self.line(6 + (i - start) * gap, text, self.focus if i == pos else 0)
                footer = "Up/Down   Enter select   " + ("Esc exit" if numbered else "Esc back")
                if options[-1][0] == "review":
                    footer += "   R review"
                self.line(visible * gap + 7, footer + f"{pos + 1}/{len(options)}".rjust(self.width - len(footer)), self.accent)
            key = self.screen.get_wch()
            if key == "\x1b":
                return None
            if not ready:
                continue
            if key in (curses.KEY_UP, curses.KEY_BTAB, "k"):
                pos = (pos - 1) % len(options)
            elif key in (curses.KEY_DOWN, "\t", "j"):
                pos = (pos + 1) % len(options)
            elif key == curses.KEY_HOME:
                pos = 0
            elif key == curses.KEY_END:
                pos = len(options) - 1
            elif key in ENTER:
                return options[pos][0]
            elif key in ("r", "R") and options[-1][0] == "review":
                return "review"
            elif numbered and any(row[0] == key for row in options):
                return key

    def edit(self, label, hint, value, validate):
        pos, error = len(value), ""
        while True:
            ready = self.frame(label, hint, 13)
            if ready:
                start = max(0, pos - self.width + 6)
                self.line(6, ("  " + value[start:]).ljust(self.width), self.focus)
                try:
                    self.screen.chgat(self.top + 6, self.left + 2 + pos - start, 1, curses.A_REVERSE | curses.A_UNDERLINE)
                except curses.error:
                    pass
                for n, line in enumerate(textwrap.wrap(error, self.width)[:2]):
                    self.line(8 + n, line, self.error)
                self.line(11, "Enter save   Ctrl+U clear   Esc cancel", self.accent)
            key = self.screen.get_wch()
            if key == "\x1b":
                return None
            if not ready:
                continue
            error = ""
            if key in ENTER:
                error = validate(value.strip())
                if not error:
                    return value.strip()
            elif key in (curses.KEY_BACKSPACE, "\x08", "\x7f") and pos:
                value, pos = value[:pos - 1] + value[pos:], pos - 1
            elif key == curses.KEY_DC:
                value = value[:pos] + value[pos + 1:]
            elif key == curses.KEY_LEFT:
                pos = max(0, pos - 1)
            elif key == curses.KEY_RIGHT:
                pos = min(len(value), pos + 1)
            elif key in (curses.KEY_HOME, "\x01"):
                pos = 0
            elif key in (curses.KEY_END, "\x05"):
                pos = len(value)
            elif key == "\x15":
                value, pos = "", 0
            elif isinstance(key, str) and key.isascii() and key.isprintable() and len(value) < 260:
                value, pos = value[:pos] + key + value[pos:], pos + 1

    def review(self, lines):
        while True:
            wrapped = [part for line in lines for part in textwrap.wrap(line, max(56, min(76, self.screen.getmaxyx()[1] - 4)))]
            ready = self.frame("Review installation", "Debian 13  /  Unprivileged LXC  /  SQLite", len(wrapped) + 9)
            if ready:
                for n, line in enumerate(wrapped):
                    self.line(n + 6, line)
                self.line(len(wrapped) + 7, "Y  Create container      Enter / Esc  Edit settings", self.accent)
            key = self.screen.get_wch()
            if key == "\x1b" or key in ENTER or key in ("n", "N"):
                return False
            if ready and key in ("y", "Y"):
                return True


DEFAULTS = dict(bridge="vmbr0", storage="local-lvm", template_storage="local",
                ip="dhcp", gateway="", cores="2", memory="1024", swap="512", disk="4")
FIELDS = {
    "node_ip": ("Public IPv4", "Internet address of your server or router."),
    "domain": ("Caddy domain", "Public name, e.g. chat.example.org. Omit https://."),
    "trusted_proxy": ("Caddy IP", "Use the proxy address seen by the container."),
    "ctid": ("Container ID", "Leave blank for the next available ID."),
    "ip": ("Container network", "Use dhcp or a static IPv4, e.g. 192.168.1.50/24."),
    "gateway": ("Gateway", "Router IPv4. Leave blank for no default route."),
    "bridge": ("Network bridge", "Bridge on the Proxmox node."),
    "storage": ("Root disk storage", "Storage for the new container's disk."),
    "template_storage": ("Template storage", "Storage for the Debian 13 template."),
    "cores": ("CPU cores", "Number of CPU cores. Minimum 1."),
    "memory": ("Memory (MiB)", "Container memory. Minimum 512 MiB."),
    "swap": ("Swap (MiB)", "Set to 0 to disable swap."),
    "disk": ("Disk (GiB)", "Include space for uploads. Minimum 2 GiB."),
}
PROFILES = [("default", "Default", "DHCP, 2 cores, 1 GiB, 4 GiB disk"),
            ("advanced", "Advanced", "Network, storage and resources")]
MODES = [("noise", "Public IPv4 with Noise", "Direct, encrypted"),
         ("caddy", "Domain with Caddy", "HTTPS reverse proxy")]


def field_error(field, value):
    if field == "node_ip":
        try:
            if addresses["public_ip"](ipaddress.IPv4Address(value).compressed):
                return ""
        except ValueError:
            pass
        return "Use a public IPv4. For a home network enter the router's external address."
    if field == "domain":
        if not addresses["public_host"](value, resolve=False) or ":" in value or not re.search("[a-zA-Z]", value):
            return "Enter a public domain without a scheme, port or path."
    elif field == "trusted_proxy":
        if not addresses["proxy_address"](value):
            return "Enter the IPv4 or IPv6 address of Caddy."
    elif field == "ctid" and value:
        if not re.fullmatch("[1-9][0-9]{2,8}", value):
            return "Choose a numeric ID between 100 and 999999999."
        if any(Path(f"/etc/pve/{folder}/{value}.conf").exists() for folder in ("lxc", "qemu-server")):
            return "This ID is already in use. Leave it blank to choose automatically."
    elif field in ("ip", "gateway"):
        if (field == "ip" and value == "dhcp") or (field == "gateway" and not value):
            return ""
        host, _, prefix = value.partition("/")
        try:
            ip = ipaddress.IPv4Address(host)
            if not ip.is_loopback and not ip.is_unspecified and not ip.is_multicast:
                if field == "gateway" and host == value:
                    return ""
                if field == "ip" and re.fullmatch("[0-9]{1,2}", prefix) and 1 <= int(prefix) <= 32:
                    return ""
        except ValueError:
            pass
        return "Use an IPv4 address with a /1 to /32 prefix, or dhcp." if field == "ip" else "Enter an IPv4 address."
    elif field in ("cores", "memory", "disk", "swap"):
        minimum = {"cores": 1, "memory": 512, "disk": 2, "swap": 0}[field]
        if not re.fullmatch("0|[1-9][0-9]{0,5}", value) or int(value) < minimum:
            return f"Enter a whole number between {minimum} and 999999."
    elif field in ("bridge", "storage", "template_storage") and not re.fullmatch("[A-Za-z0-9][A-Za-z0-9._-]{0,62}", value):
        return "Enter a valid Proxmox resource name."
    return ""


def resources(field):
    if field == "bridge":
        return sorted(path.parent.name for path in Path("/sys/class/net").glob("*/bridge")
                      if not field_error(field, path.parent.name))
    kind = "rootdir" if field == "storage" else "vztmpl"
    try:
        output = subprocess.run(["pvesm", "status", "--content", kind, "--enabled", "1"],
                                capture_output=True, text=True, check=True, timeout=5)
    except (OSError, subprocess.SubprocessError):
        return []
    return [row[0] for line in output.stdout.splitlines() if len(row := line.split()) >= 3
            and row[2] == "active" and not field_error(field, row[0])]


def settings(ui):
    profile = ui.choose("Installation profile", "Both options install Rokat Server and SFU.", PROFILES)
    if not profile:
        return None
    mode = ui.choose("Connection", "How will people connect to your server?", MODES)
    if not mode:
        return None
    values = dict(DEFAULTS, domain="", node_ip="", trusted_proxy="", ctid="")
    available = {key: resources(key) for key in ("bridge", "storage", "template_storage")}
    for key, names in available.items():
        if names and values[key] not in names:
            values[key] = names[0]
    focus = "domain" if mode == "caddy" else "node_ip"
    while True:
        active = values if profile == "advanced" else {**values, **DEFAULTS}
        required = ["domain", "node_ip", "trusted_proxy"] if mode == "caddy" else ["node_ip"]
        missing = next((key for key in required if not active[key]), None)
        unavailable = next((key for key, names in available.items() if names and active[key] not in names), None)
        keys = required + ["ctid"]
        if profile == "advanced":
            keys += [key for key in DEFAULTS if key != "gateway" or active["ip"] != "dhcp"]
        rows = [("profile", "Profile", profile.title()), ("mode", "Connection", mode.title())]
        for key in keys:
            empty = {"ctid": "Auto", "gateway": "None"}.get(key, "Required")
            rows.append((key, FIELDS[key][0], active[key] or empty))
        rows.append(("review", "Review installation", "Next >"))
        hint = "Select a setting to edit. Esc returns to the main menu."
        if unavailable:
            hint = f"{active[unavailable]} unavailable. Choose Advanced to change it."
        key = ui.choose("New container", hint, rows, focus)
        if key is None:
            return None
        focus = key
        if key == "profile":
            profile = ui.choose("Installation profile", "Default keeps the standard network and resources.", PROFILES, profile) or profile
        elif key == "mode":
            mode = ui.choose("Connection", "Only the selected mode will be configured.", MODES, mode) or mode
        elif key == "review":
            if missing or unavailable:
                focus = missing or ("profile" if profile == "default" else unavailable)
                continue
            args, lines = installation(active, mode)
            if ui.review(lines):
                return args
        else:
            label, help_text = FIELDS[key]
            if available.get(key):
                options = [(name, name, "") for name in available[key]]
                choice = ui.choose(label, help_text, options, values[key])
                if choice:
                    values[key] = choice
                continue
            value = ui.edit(label, help_text, values[key], lambda text: field_error(key, text))
            if value is not None:
                values[key] = value
                if key in required:
                    focus = next((name for name in required if not values[name]),
                                 "ip" if profile == "advanced" else "review")
                elif key == "ip" and value != "dhcp":
                    focus = "gateway"


def installation(data, mode):
    ip = data["node_ip"]
    url = "https://" + data["domain"].lower() if mode == "caddy" else f"http://{ip}:5080"
    args = ["--public-url", url, "--node-ip", ip]
    if mode == "caddy":
        args.extend(["--trusted-proxy", data["trusted_proxy"]])
    if data["ctid"]:
        args.extend(["--ctid", data["ctid"]])
    gateway = data["gateway"] if data["ip"] != "dhcp" else ""
    for key in DEFAULTS:
        if key != "gateway":
            args.extend(["--" + key.replace("_", "-"), data[key]])
    if gateway:
        args.extend(["--gateway", gateway])
    lines = [
        f"CT {data['ctid'] or 'auto'}    {data['cores']} cores   {data['memory']} MiB RAM   {data['swap']} MiB swap   {data['disk']} GiB disk",
        f"Storage    {data['storage']}   /   Templates    {data['template_storage']}",
        f"Network    {data['bridge']}   /   {data['ip']}" + (f" via {gateway}" if gateway else ""),
        f"{mode.title():10} {url}",
        f"Media      {ip}   /   UDP 3478, 7882, 30000-30049 to LXC",
        f"Caddy      {data['trusted_proxy']}   /   TCP 80, 443 to proxy, then 5080 to LXC"
        if mode == "caddy" else "Direct     Forward TCP 5080 to the LXC.",
        "Host       Raise UDP buffer limits to 16 MiB if lower.",
    ]
    return args, lines


def main(screen, action, version):
    ui = Terminal(screen, version)
    if action == "menu":
        return [ui.choose("Rokat Server", "Debian 13  /  Unprivileged LXC  /  AMD64", MENU, numbered=True) or "0"]
    return settings(ui)


if __name__ == "__main__":
    try:
        result = curses.wrapper(main, sys.argv[1], sys.argv[2])
        if not result:
            sys.exit(1)
        # Shell reads NUL-separated arguments. No user input is evaluated as code.
        with os.fdopen(3, "wb") as output:
            for argument in result:
                output.write(argument.encode("utf-8") + b"\0")
    except KeyboardInterrupt:
        sys.exit(130)
