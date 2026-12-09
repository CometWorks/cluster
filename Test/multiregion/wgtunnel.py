#!/usr/bin/env python3
"""WireGuard for the netns bed without the `wg` tool: keys and peer configuration over netlink (pyroute2).

    wgtunnel.py keys                                   two key pairs: PRIV_A PUB_A PRIV_B PUB_B
    wgtunnel.py conf IFACE PRIV|@KEYFILE PORT PEER_PUB ENDPOINT ALLOWED_IP
"""

from __future__ import annotations

import base64
import sys

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey


def keys() -> list[str]:
    out = []
    for _ in range(2):
        key = X25519PrivateKey.generate()
        raw = serialization.Encoding.Raw
        out.append(base64.b64encode(key.private_bytes(raw, serialization.PrivateFormat.Raw,
                                                      serialization.NoEncryption())).decode())
        out.append(base64.b64encode(key.public_key().public_bytes(raw, serialization.PublicFormat.Raw)).decode())
    return out


def conf(iface: str, private: str, port: str, peer_public: str, endpoint: str, allowed: str) -> None:
    from pyroute2 import WireGuard

    if private.startswith("@"):  # a key file, so the key does not show in the process list
        private = open(private[1:]).read().strip()

    host, _, peer_port = endpoint.rpartition(":")
    WireGuard().set(iface, private_key=private, listen_port=int(port),
                    peer={"public_key": peer_public, "endpoint_addr": host, "endpoint_port": int(peer_port),
                          "persistent_keepalive": 25, "allowed_ips": [allowed]})


if __name__ == "__main__":
    if sys.argv[1:2] == ["keys"]:
        print(" ".join(keys()))
    elif sys.argv[1:2] == ["conf"] and len(sys.argv) == 8:
        conf(*sys.argv[2:])
    else:
        print(__doc__)
        sys.exit(2)
