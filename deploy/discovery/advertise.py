"""Announce the reachable Pacanido listener to the LAN with DNS-SD (Android TV discovery).

Runs in the host network next to the server. Without settings it announces the server on the
IPv4 address of the default route under the host name. PACANIDO_DISCOVERY_IP, _NAME, _PORT and
_TLS_HOST override the detected values, and PACANIDO_DISCOVERY=off disables the announcement.
Configuration problems are logged and do not stop the container, so it never restarts in a loop.
"""

import http.client
import ipaddress
import json
import os
import signal
import socket
import threading
import uuid

SERVICE = "_pacanido._tcp.local."
PATH = "/api/discovery"
CHECK_SECONDS = 10
OFF = {"off", "false", "0", "no", "disabled"}


def log(message):
    print(message, flush=True)


def usable(address):
    return address.is_private and not (address.is_loopback or address.is_link_local or address.is_multicast or address.is_unspecified)


def detect_address():
    """The private IPv4 address of the interface that holds the default route, or None."""
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        # Connecting a UDP socket selects the route and source address without sending anything.
        probe.connect(("192.0.2.1", 9))
        address = ipaddress.IPv4Address(probe.getsockname()[0])
    except OSError:
        return None
    finally:
        probe.close()
    return address if usable(address) else None


def instance_name(configured, hostname):
    """The label clients show: the configured name, else the host name, at most 63 bytes."""
    name = (configured or "").strip() or (hostname or "").split(".")[0].strip() or "Pacanido"
    encoded = name.encode()[:63]
    return encoded.decode(errors="ignore").strip() or "Pacanido"


class Settings:
    def __init__(self, env, hostname):
        self.enabled = env.get("PACANIDO_DISCOVERY", "").strip().lower() not in OFF
        self.tls_host = env.get("PACANIDO_DISCOVERY_TLS_HOST", "").strip()
        port = env.get("PACANIDO_DISCOVERY_PORT", "").strip()
        if port and not (port.isdigit() and 1 <= int(port) <= 65535):
            raise ValueError("PACANIDO_DISCOVERY_PORT must be a port number from 1 to 65535")
        self.port = int(port) if port else (443 if self.tls_host else 8080)
        self.address = None
        configured = env.get("PACANIDO_DISCOVERY_IP", "").strip()
        if configured:
            try:
                self.address = ipaddress.IPv4Address(configured)
            except ValueError:
                raise ValueError("PACANIDO_DISCOVERY_IP must be an IPv4 address") from None
            if not usable(self.address):
                raise ValueError("PACANIDO_DISCOVERY_IP must be a private LAN address")
        self.name = instance_name(env.get("PACANIDO_DISCOVERY_NAME"), hostname)
        self.properties = {"scheme": "https" if self.tls_host else "http", "path": PATH}
        if self.tls_host:
            self.properties["tlsHost"] = self.tls_host

    def current_address(self):
        return self.address or detect_address()


def discover(host, port, tls):
    transport = http.client.HTTPSConnection if tls else http.client.HTTPConnection
    connection = transport(host, port, timeout=4)
    try:
        connection.request("GET", PATH)
        response = connection.getresponse()
        if response.status != 200:
            return None
        return uuid.UUID(json.loads(response.read(65536))["serverId"])
    except (OSError, http.client.HTTPException, ValueError, KeyError, TypeError, AttributeError):
        return None
    finally:
        connection.close()


class Announcer:
    """Keeps at most one announcement registered on one interface."""

    def __init__(self, settings):
        self.settings = settings
        self.network = None
        self.address = None
        self.active = None
        self.server_id = None

    def withdraw(self):
        if self.active:
            self.network.unregister_service(self.active)
            self.active = None
            log("Withdrew Pacanido announcement")
        self.server_id = None

    def close(self):
        self.withdraw()
        if self.network:
            self.network.close()
            self.network = None

    def update(self, address, server_id):
        from zeroconf import IPVersion, ServiceInfo, Zeroconf

        if address != self.address:
            self.close()
            self.address = address
            if address:
                self.network = Zeroconf(interfaces=[str(address)], ip_version=IPVersion.V4Only)
        if server_id == self.server_id:
            return
        self.withdraw()
        if server_id and self.network:
            s = self.settings
            self.active = ServiceInfo(
                SERVICE, f"{s.name}.{SERVICE}", addresses=[address.packed], port=s.port,
                properties=s.properties, server=f"pacanido-{server_id}.local.",
            )
            self.network.register_service(self.active, allow_name_change=True)
            log(f"Announcing {self.active.name} on {address}:{s.port}")
            self.server_id = server_id


def main():
    stopping = threading.Event()
    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, lambda *_: stopping.set())
    try:
        settings = Settings(os.environ, socket.gethostname())
    except ValueError as error:
        log(f"LAN discovery is off: {error}. Fix the setting and restart this container.")
        stopping.wait()
        return
    if not settings.enabled:
        log("LAN discovery is off (PACANIDO_DISCOVERY). Clients can still connect by address.")
        stopping.wait()
        return

    announcer = Announcer(settings)
    problem = None
    try:
        while not stopping.is_set():
            address = settings.current_address()
            server_id = None
            if not address:
                report = ("No private IPv4 address found for LAN discovery. Run this container in the host network "
                          "or set PACANIDO_DISCOVERY_IP.")
            else:
                server_id = discover(settings.tls_host or str(address), settings.port, bool(settings.tls_host))
                report = None if server_id else (
                    f"Pacanido does not answer at {settings.tls_host or address}:{settings.port}, not announcing. "
                    "Check that the server is running and PACANIDO_HTTP_PORT matches its published port.")
            # Report a problem once, not every ten seconds.
            if report != problem:
                if report:
                    log(report)
                problem = report
            announcer.update(address, server_id)
            stopping.wait(CHECK_SECONDS)
    finally:
        announcer.close()


if __name__ == "__main__":
    main()
