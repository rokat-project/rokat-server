#!/usr/bin/env python3
"""Validate addresses advertised to Rokat clients, including every DNS result."""

import ipaddress
import re
import socket
import sys
from urllib.parse import quote, urlsplit


EXCLUDED = tuple(map(ipaddress.ip_network, (
    "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8",
    "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
    "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24",
    "203.0.113.0/24", "224.0.0.0/3", "2001::/23", "2001:db8::/32",
    "2002::/16", "3fff::/20",
)))
GLOBAL_IPV6 = ipaddress.ip_network("2000::/3")


def public_ip(value):
    address = ipaddress.ip_address(value)
    if isinstance(address, ipaddress.IPv6Address) and address.ipv4_mapped:
        address = address.ipv4_mapped
    if isinstance(address, ipaddress.IPv6Address) and address not in GLOBAL_IPV6:
        return False
    return not any(address.version == prefix.version and address in prefix for prefix in EXCLUDED)


def public_host(host, resolve=True):
    if not host or "%" in host:
        return False
    try:
        return public_ip(host)
    except ValueError:
        pass
    host = host.lower()
    if (len(host) > 253 or "." not in host
            or host == "localhost" or host.endswith(
                (".localhost", ".local", ".lan", ".internal", ".home", ".home.arpa", ".localdomain"))
            or host == "home.arpa"
            or re.fullmatch(r"[0-9.]+", host)
            or any(not re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label)
                   for label in host.split("."))):
        return False
    if not resolve:
        return True
    try:
        answers = socket.getaddrinfo(host, None, type=socket.SOCK_STREAM)
        return bool(answers) and all(public_ip(answer[4][0]) for answer in answers)
    except (OSError, ValueError):
        return False


def public_url(value, resolve=True):
    try:
        if (len(value) > 2048 or not value.startswith(("http://", "https://"))
                or any(character.isspace() for character in value)
                or any(character in value for character in "\\?#")):
            return False
        url = urlsplit(value)
        return (url.scheme in ("http", "https") and bool(url.netloc)
                and not url.netloc.endswith(":")
                and url.username is None and url.password is None
                and url.path in ("", "/") and not url.query and not url.fragment
                and (url.port is None or 1 <= url.port <= 65535)
                and public_host(url.hostname, resolve))
    except ValueError:
        return False


def proxy_address(value):
    try:
        if "%" in value:
            return False
        address = ipaddress.ip_address(value)
        return not address.is_unspecified and not address.is_multicast and not (
            address.version == 4 and int(address) < (1 << 24))
    except ValueError:
        return False


if __name__ == "__main__":
    if sys.version_info < (3, 11):
        print("Python 3.11+ is required to validate public addresses.", file=sys.stderr)
        sys.exit(2)
    if len(sys.argv) == 3 and sys.argv[1] == "invite":
        if not public_url(sys.argv[2], resolve=False):
            sys.exit(1)
        print("rokat://connect?v=1&server=" + quote(sys.argv[2], safe=""))
        sys.exit(0)
    if len(sys.argv) != 3 or sys.argv[1] not in ("host", "url", "ipv4", "proxy", "host-syntax", "url-syntax"):
        sys.exit(2)
    kind, value = sys.argv[1:]
    try:
        valid = (proxy_address(value) if kind == "proxy" else
                 public_url(value, kind == "url") if kind.startswith("url") else
                 public_host(value, kind == "host") if kind.startswith("host") else
                 isinstance(ipaddress.ip_address(value), ipaddress.IPv4Address) and public_ip(value))
    except ValueError:
        valid = False
    sys.exit(0 if valid else 1)
