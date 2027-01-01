"""What a stopped cluster has saved, read from its Registry, and what differs between two such states.

capture() converts every unit save with the world tool of the package under test and sums up each grid, character, bag
and floating object. compare() names what is missing, new or different: the units and whether they are offline,
blocks, owners, integrity, cargo, places. Power, gas and timers run on and are left out.
"""

from __future__ import annotations

import base64
import hashlib
import json
import os
import shutil
import sqlite3
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path

XSI = "http://www.w3.org/2001/XMLSchema-instance"
TYPE = f"{{{XSI}}}type"
NS = f'xmlns:xsi="{XSI}" xmlns:xsd="http://www.w3.org/2001/XMLSchema"'
EMPTY = {
    "Sandbox.sbc": f"<MyObjectBuilder_Checkpoint {NS}><SessionName>x</SessionName></MyObjectBuilder_Checkpoint>",
    "SANDBOX_0_0_0_.sbs": f"<MyObjectBuilder_Sector {NS}><Position><X>0</X><Y>0</Y><Z>0</Z></Position>"
    "<SectorObjects /></MyObjectBuilder_Sector>",
}


def _items(element: ET.Element) -> dict[str, float]:
    items: Counter = Counter()
    for item in element.iter("MyObjectBuilder_InventoryItem"):
        content = item.find("PhysicalContent")
        if content is None:
            content = item.find("Content")
        kind = (content.get(TYPE) or "").replace("MyObjectBuilder_", "")
        items[f"{kind}/{content.findtext('SubtypeName')}"] += float(
            item.findtext("Amount")
        )
    return {kind: round(amount, 2) for kind, amount in sorted(items.items())}


def _entity(element: ET.Element) -> dict:
    at = element.find("PositionAndOrientation/Position")
    speed = element.find("LinearVelocity")
    row = {
        "moves": speed is not None
        and max(abs(float(speed.get(axis) or 0)) for axis in "xyz") > 0.05,
        "type": (element.get(TYPE) or "").replace("MyObjectBuilder_", ""),
        "at": [round(float(at.get(axis)), 1) for axis in "xyz"],
        "items": _items(element),
    }
    if (blocks := element.find("CubeBlocks")) is not None:
        row |= {
            "name": element.findtext("DisplayName"),
            "blocks": len(blocks),
            "owners": Counter(b.findtext("Owner") or "0" for b in blocks),
            "builders": Counter(b.findtext("BuiltBy") or "0" for b in blocks),
            "integrity": round(
                sum(float(b.findtext("IntegrityPercent") or 1) for b in blocks), 1
            ),
            "names": sorted(filter(None, (b.findtext("CustomName") for b in blocks))),
            "pilots": sorted(
                filter(None, (p.findtext("EntityId") for p in element.iter("Pilot")))
            ),
        }
    else:
        row["name"] = element.findtext("DisplayName") or element.findtext("Name")
        for tag in ("Enabled", "Radius", "Shape", "OwningPlayerIdentityId"):
            if (text := element.findtext(tag)) is not None:
                row[tag] = text
    return row


def capture(root: Path, tool: Path, ds64: Path) -> dict:
    """The state in the Registry of the stopped cluster in this run root."""
    with tempfile.TemporaryDirectory(prefix="state-at-rest-", dir=root) as work:
        copy, world, units, out = (
            Path(work) / name for name in ("registry", "world", "units", "out")
        )
        copy.mkdir()
        for file in (root / "gateway-registry").glob("registry.db*"):
            shutil.copy(file, copy)
        with sqlite3.connect(copy / "registry.db") as db:
            rows, saves = (
                {
                    int(key): json.loads(value)
                    for key, value in db.execute(f'SELECT k, v FROM "{table}"')
                }
                for table in ("Units", "UnitSaves")
            )
        (world / "saves").mkdir(parents=True)
        for name, text in EMPTY.items():
            (world / name).write_text(text)
        units.mkdir()
        for unit in rows.keys() & saves.keys():
            save, body = saves[unit], base64.b64decode(saves[unit]["Body"])
            if hashlib.sha256(body).hexdigest().upper() != save["Sha256"].upper():
                raise ValueError(f"the save of unit {unit} doesn't match its hash")
            name = f"U-{unit}-s{save['Stamp']}-g{save['Grids']}.gz"
            (units / name).write_bytes(body)
        env = {
            **os.environ,
            "SPACE_ENGINEERS_BIN64": str(ds64),
            "SPACE_ENGINEERS_ROOT": str(ds64.parent),
            "MAGNETAR_WORLD_LOG": str(Path(work) / "tool.log"),
        }
        command = ["dotnet", str(tool), "to-vanilla", str(world), str(out)]
        done = subprocess.run(
            [*command, "--units", str(units)], capture_output=True, text=True, env=env
        )
        if done.returncode:
            raise RuntimeError((done.stdout + done.stderr)[-2000:])
        sector = ET.parse(out / "SANDBOX_0_0_0_.sbs").getroot()
    return {
        "units": {
            str(unit): {"offline": row["Offline"], "saved": unit in saves}
            for unit, row in rows.items()
        },
        "entities": {
            e.findtext("EntityId"): _entity(e)
            for e in sector.iter("MyObjectBuilder_EntityBase")
        },
    }


def summary(state: dict) -> str:
    kinds = Counter(row["type"] for row in state["entities"].values())
    offline = sum(row["offline"] for row in state["units"].values())
    blocks = sum(row.get("blocks", 0) for row in state["entities"].values())
    cargo = sum(sum(row["items"].values()) for row in state["entities"].values())
    return f"{len(state['units'])} units, {offline} offline; {dict(kinds)}, {blocks} blocks, {cargo:.1f} items"


def compare(
    before: dict, after: dict, moved: float = 1, ignore: tuple = ()
) -> list[str]:
    """What differs. A place counts from that many meters on, and only for what stood still."""
    found = []
    for kind in ("units", "entities"):
        old, new = before[kind], after[kind]
        found += [f"{kind}: {id} is gone: {old[id]}" for id in old.keys() - new.keys()]
        found += [f"{kind}: {id} is new: {new[id]}" for id in new.keys() - old.keys()]
        for id in old.keys() & new.keys():
            for key in (old[id].keys() | new[id].keys()) - {"moves", *ignore}:
                a, b = old[id].get(key), new[id].get(key)
                if key == "at" and (
                    old[id]["moves"] or max(abs(x - y) for x, y in zip(a, b)) < moved
                ):
                    continue
                if a != b:
                    found.append(f"{kind}: {id} {key}: {a} -> {b}")
    return sorted(found)
