"""Publish the reachable Pacanido listener on one IPv4 multicast interface."""

import http.client
import ipaddress
import json
import os
import signal
import threading
import uuid

from zeroconf import IPVersion, ServiceInfo, Zeroconf

SERVICE = "_pacanido._tcp.local."
PATH = "/api/discovery"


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


def main():
    address = ipaddress.IPv4Address(os.environ["PACANIDO_DISCOVERY_IP"])
    if address.is_loopback or address.is_multicast or address.is_unspecified:
        raise ValueError("PACANIDO_DISCOVERY_IP must identify a LAN interface")
    name = os.environ.get("PACANIDO_DISCOVERY_NAME", "Pacanido")
    if not name.strip() or len(name.encode()) > 63:
        raise ValueError("PACANIDO_DISCOVERY_NAME must be a DNS label of 1–63 bytes")
    tls_host = os.environ.get("PACANIDO_DISCOVERY_TLS_HOST", "")
    port = int(os.environ.get("PACANIDO_DISCOVERY_PORT") or (443 if tls_host else 8080))
    if not 1 <= port <= 65535:
        raise ValueError("PACANIDO_DISCOVERY_PORT must be 1–65535")
    properties = {"scheme": "https" if tls_host else "http", "path": PATH}
    if tls_host:
        properties["tlsHost"] = tls_host

    stopping = threading.Event()
    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, lambda *_: stopping.set())
    network = Zeroconf(interfaces=[str(address)], ip_version=IPVersion.V4Only)
    active = None
    current_id = None
    try:
        while not stopping.is_set():
            server_id = discover(tls_host or str(address), port, bool(tls_host))
            if server_id != current_id:
                if active:
                    network.unregister_service(active)
                    active = None
                    print("Withdrew Pacanido announcement")
                if server_id:
                    active = ServiceInfo(
                        SERVICE, f"{name}.{SERVICE}", addresses=[address.packed],
                        port=port, properties=properties, server=f"pacanido-{server_id}.local.",
                    )
                    network.register_service(active, allow_name_change=True)
                    print(f"Announcing {active.name} on {address}:{port}")
                current_id = server_id
            stopping.wait(10)
    finally:
        if active:
            network.unregister_service(active)
        network.close()


if __name__ == "__main__":
    main()
