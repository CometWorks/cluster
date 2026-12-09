#!/usr/bin/env python3
"""Internet for the netns bed without privileges: an HTTP CONNECT proxy in the host's network that
listens on a Unix socket (files cross network namespaces), and a relay inside each namespace from
127.0.0.1:PORT to that socket. The bed exports HTTPS_PROXY/HTTP_PROXY=http://127.0.0.1:PORT and
NO_PROXY for the cluster's own addresses, so Magnetar and Pulsar reach GitHub and the cluster's
traffic stays on the veth.

    uplink.py proxy SOCKET          # host network
    uplink.py relay PORT SOCKET     # inside a namespace
"""

from __future__ import annotations

import asyncio
import sys


async def pipe(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
    try:
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()
    except (ConnectionError, asyncio.IncompleteReadError):
        pass
    finally:
        try:
            writer.close()
        except Exception:
            pass


async def splice(a_reader, a_writer, b_reader, b_writer) -> None:
    await asyncio.gather(pipe(a_reader, b_writer), pipe(b_reader, a_writer))


async def proxy_client(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
    try:
        head = await reader.readuntil(b"\r\n\r\n")
        method, target, _ = head.split(b"\r\n", 1)[0].decode("latin-1").split(" ", 2)
        if method != "CONNECT":
            writer.write(b"HTTP/1.1 501 Only CONNECT\r\n\r\n")
            await writer.drain()
            writer.close()
            return
        host, port = target.rsplit(":", 1)
        up_reader, up_writer = await asyncio.wait_for(asyncio.open_connection(host, int(port)), 30)
    except Exception as error:
        writer.write(f"HTTP/1.1 502 {type(error).__name__}\r\n\r\n".encode())
        await writer.drain()
        writer.close()
        return
    writer.write(b"HTTP/1.1 200 Connection established\r\n\r\n")
    await writer.drain()
    await splice(reader, writer, up_reader, up_writer)


async def relay_client(reader, writer, socket_path: str) -> None:
    try:
        up_reader, up_writer = await asyncio.open_unix_connection(socket_path)
    except OSError:
        writer.close()
        return
    await splice(reader, writer, up_reader, up_writer)


async def main(argv: list[str]) -> None:
    if argv[:1] == ["proxy"] and len(argv) == 2:
        server = await asyncio.start_unix_server(proxy_client, path=argv[1])
    elif argv[:1] == ["relay"] and len(argv) == 3:
        server = await asyncio.start_server(lambda r, w: relay_client(r, w, argv[2]), "127.0.0.1", int(argv[1]))
    else:
        raise SystemExit(__doc__)
    async with server:
        await server.serve_forever()


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1:]))
