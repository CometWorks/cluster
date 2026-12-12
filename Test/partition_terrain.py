"""One contact area per disposable world. Each holder owns its own SQLite file.

The bench serializes requests. A whole padded box belongs to one partition, even
when it crosses eight cells. No reader may infer a committed edit from one file.
"""

import base64
import hashlib
import itertools
import json
import sqlite3
import sys
import zlib


def digest(data):
    return hashlib.sha256(data).hexdigest()


def encode(obj):
    return json.dumps(obj, sort_keys=True, separators=(",", ":")).encode()


def cells(low, side, width=64):
    axes = [range(i // width, (i + side - 1) // width + 1) for i in low]
    return list(map(list, itertools.product(*axes)))


def pack(source, edited):
    """The mask keeps an explicit zero distinct from a sample we never touched."""
    if len(source) != len(edited) or len(source) % 2:
        raise ValueError("Mismatched content and material planes")
    n = len(source) // 2
    mask = bytearray((n + 7) // 8)
    pairs = bytearray()
    for i in range(n):
        if source[i] != edited[i] or source[i + n] != edited[i + n]:
            mask[i // 8] |= 1 << (i % 8)
            pairs.extend((edited[i], edited[i + n]))
    return zlib.compress(mask + pairs, 1)


def unpack(source, block):
    raw = zlib.decompress(block)
    n = len(source) // 2
    j = (n + 7) // 8
    restored = bytearray(source)
    for i in range(n):
        if raw[i // 8] & (1 << (i % 8)):
            restored[i], restored[i + n] = raw[j : j + 2]
            j += 2
    if j != len(raw):
        raise ValueError("Bad sample count")
    return bytes(restored)


class Holder:
    def __init__(self, path):
        self.db = sqlite3.connect(path)
        self.db.executescript("""
            pragma synchronous=full;
            create table if not exists blocks(hash text primary key, data blob not null);
            create table if not exists manifests(seq integer primary key, hash text unique, body blob not null);
        """)

    def head(self):
        row = self.db.execute(
            "select hash,body from manifests order by seq desc limit 1"
        ).fetchone()
        if not row:
            return None
        if digest(row[1]) != row[0]:
            raise ValueError("Corrupt manifest")
        return json.loads(row[1])

    def read(self, key):
        row = self.db.execute("select data from blocks where hash=?", (key,)).fetchone()
        if not row or digest(row[0]) != key:
            raise ValueError("Missing or corrupt terrain block " + key)
        return row[0]

    def commit(self, manifest, block=None):
        if manifest["format"] != 1:
            raise ValueError("Unsupported terrain format")
        body = encode(manifest)
        key = digest(body)
        with self.db:
            self.db.execute("begin immediate")
            old = self.head()
            retry = old is not None and encode(old) == body
            op = manifest["op"]
            if old is None:
                if (
                    op != "claim"
                    or manifest["parent"]
                    or manifest["generation"] != 1
                    or manifest["revision"] != 0
                ):
                    raise ValueError("Missing parent")
            elif not retry:
                transfer = op == "transfer"
                if (
                    manifest["parent"] != digest(encode(old))
                    or manifest["area"] != old["area"]
                    or manifest["generation"] != old["generation"] + transfer
                    or manifest["revision"] != old["revision"] + 1
                    or manifest["writer"] != old["owner"]
                    or (not transfer and manifest["owner"] != old["owner"])
                ):
                    raise ValueError("Stale partition grant")
                if op in ("transfer", "pin"):
                    if (
                        manifest["block"] != old["block"]
                        or manifest["samples"] != old["samples"]
                    ):
                        raise ValueError("Transfer changed terrain")
                elif op not in ("edit", "reset") or old["owner"] is None:
                    raise ValueError("No active writer")
            if (
                op in ("claim", "reset")
                and manifest["samples"] != manifest["area"]["source"]
            ):
                raise ValueError("Wrong pristine source")
            if block is not None:
                if digest(block) != manifest["block"]:
                    raise ValueError("Wrong terrain block")
                # A verified retry can replace a damaged copy, including a pinned block.
                self.db.execute(
                    "insert into blocks values(?,?) on conflict(hash) do update "
                    "set data=excluded.data where data<>excluded.data",
                    (manifest["block"], block),
                )
            self.read(manifest["block"])
            if not retry:
                self.db.execute(
                    "insert into manifests(hash,body) values(?,?)", (key, body)
                )
        return key


class Pair:
    def __init__(self, first, second):
        self.holders = first, second
        self.current = None
        self.ready = None

    def recover(self):
        self.ready = self.current = None
        a, b = (h.head() for h in self.holders)
        if encode(a) != encode(b):
            raise ValueError("Holders disagree, retry the outstanding group")
        self.current = a
        return a

    def publish(self, manifest, block=None):
        self.ready = self.current = None
        key = digest(encode(manifest))
        # A retry can reach the lagging holder first. Check both before either advances.
        for holder in self.holders:
            head = holder.head()
            found = digest(encode(head)) if head is not None else None
            if found not in (manifest["parent"], key):
                raise ValueError("Conflicting terrain publication")
        for holder in self.holders:
            if holder.commit(manifest, block) != key:
                raise ValueError("Unconfirmed manifest")
        self.current = manifest
        return key

    def claim(self, world, storage, low, side, owner, source):
        if (
            len(low) != 3
            or min(low) < 0
            or not 1 <= side <= 64
            or len(source) != 2 * side**3
            or owner is None
        ):
            raise ValueError("Bad contact area")
        area = dict(
            world=world,
            storage=storage,
            low=list(low),
            side=side,
            cells=cells(low, side),
            source=digest(source),
        )
        block = pack(source, source)
        return self.publish(
            dict(
                format=1,
                op="claim",
                area=area,
                owner=owner,
                writer=owner,
                generation=1,
                revision=0,
                parent=None,
                block=digest(block),
                samples=digest(source),
            ),
            block,
        )

    def install(self, owner, source, apply):
        """Apply and read back both planes before allowing the next scripted edit."""
        self.ready = None
        head = self.recover()
        if not head or head["format"] != 1 or digest(source) != head["area"]["source"]:
            raise ValueError("Unverified terrain source")
        for holder in self.holders:
            try:
                block = holder.read(head["block"])
                if digest(block) != head["block"]:
                    raise ValueError("Block changed in transit")
                break
            except ValueError:
                if holder is self.holders[-1]:
                    raise
        samples = unpack(source, block)
        if digest(samples) != head["samples"] or apply(samples) != samples:
            raise ValueError("Terrain install mismatch")
        if owner == head["owner"]:
            self.ready = owner
        return samples

    def change(self, owner, op, *, target=None, source=None, edited=None):
        head = self.current
        if not head or owner != head["owner"]:
            raise ValueError("Stale owner")
        block = None
        manifest = dict(
            head,
            op=op,
            parent=digest(encode(head)),
            writer=owner,
            revision=head["revision"] + 1,
        )
        if op == "transfer":
            manifest.update(owner=target, generation=head["generation"] + 1)
        elif op in ("edit", "reset"):
            if (
                owner is None
                or self.ready != owner
                or digest(source) != head["area"]["source"]
            ):
                raise ValueError("Writer has not installed this revision")
            block = pack(source, edited)
            manifest.update(block=digest(block), samples=digest(edited))
        return self.publish(manifest, block)


# Newline-delimited RPC for a second holder over a private pipe (e.g. SSH).
class Peer:
    def __init__(self, stream):
        self.stream = stream
        self.sent = self.received = 0

    def call(self, op, **args):
        line = encode(dict(op=op, **args)) + b"\n"
        self.sent += len(line)
        self.stream.write(line)
        self.stream.flush()
        reply = self.stream.readline()
        self.received += len(reply)
        if not reply:
            raise ConnectionError("Lost holder")
        result = json.loads(reply)
        if "error" in result:
            raise ValueError(result["error"])
        return result["value"]

    def head(self):
        return self.call("head")

    def read(self, key):
        return base64.b64decode(self.call("read", key=key), validate=True)

    def commit(self, manifest, block=None):
        return self.call(
            "commit",
            manifest=manifest,
            block=base64.b64encode(block).decode() if block else None,
        )


def serve(path):
    holder = Holder(path)
    for line in sys.stdin.buffer:
        try:
            cmd = json.loads(line)
            if cmd["op"] == "head":
                value = holder.head()
            elif cmd["op"] == "read":
                value = base64.b64encode(holder.read(cmd["key"])).decode()
            elif cmd["op"] == "commit":
                value = holder.commit(
                    cmd["manifest"],
                    (
                        base64.b64decode(cmd["block"], validate=True)
                        if cmd["block"]
                        else None
                    ),
                )
            else:
                raise ValueError("Unknown operation")
            reply = dict(value=value)
        except ValueError as exc:
            reply = dict(error=str(exc))
        print(json.dumps(reply), flush=True)


if __name__ == "__main__":
    serve(sys.argv[1])
