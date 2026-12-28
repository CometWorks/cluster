"""What a player's node counts as given to that player, against what the player's game has.

A game drops an object that comes before what it hangs under, and doesn't tell the node. The node then never sends it
again: a panel's text or a door's buttons stay as they were until the player's next change of node or login.
"""

from __future__ import annotations

import json
import time
from collections import Counter
from pathlib import Path

from scenarios_wa_ops import _poll, _try

# No game ever has a body's, on any version.
NEVER = "MyCharacterClosestDetectorComponent"
# Parts whose confirmation was still on its way when the player left a node: 0 to 35 in 150 runs up to 0.4.46. With
# parts that were sent before their block it was 150 to 4,800.
NEVER_LOADED = 50


def lacks(rig, client: int) -> dict[str, str] | None:
    """{network id: what it is} of what the client's node counts as given and the client doesn't have."""
    probe, asked = rig.probes[client], time.time() * 1000

    def told() -> dict[str, str] | None:
        return _try(rig.node, rig.session(client), f"/keep-view-given?client={client}")

    given = told()
    Path(f"{probe.path}.ids").write_text("0")
    rows = _poll(
        lambda: [
            row["objects"]
            for row in probe.events()
            if row["e"] == "ids" and row["t"] >= asked
        ],
        10,
    )
    if given is None or not rows:
        return None
    missing = {k: v for k, v in given.items() if k not in rows[-1] and NEVER not in v}
    # On a line with losses the node's answer can be 15 s old: what it has taken away since then isn't missing.
    still = told() if missing else {}
    return None if still is None else {k: v for k, v in missing.items() if k in still}


def check_given(rig, leg: str) -> None:
    """At the end of a leg: 30 s for what is still on its way."""
    away = getattr(rig, "logged_off", set()) | getattr(rig, "dead", set())
    for client in rig.clients:
        if client in away:
            continue
        found: list = []

        def none() -> bool:
            found.append(lacks(rig, client))
            return found[-1] == {}

        clean, left = _poll(none, 30), found[-1]
        kinds = Counter(v.split(" of ")[0] for v in (left or {}).values())
        rig.bench.check(
            f"{leg}: client {client % 10} lacks nothing that its node counts as given",
            bool(clean),
            (
                "no answer"
                if left is None
                else f"{len(left)}: {json.dumps(kinds)} {json.dumps(list(left.items())[:4])}"
            ),
        )


def check_never_loaded(rig, nodes) -> None:
    for name in nodes:
        counters = (_try(rig.node, name, "/keep-view") or {}).get("counters")
        if counters is None:
            continue
        lost = counters.get("neverLoaded", 0)
        rig.bench.check(
            f"{name}: at most {NEVER_LOADED} objects that a client never confirmed",
            lost <= NEVER_LOADED,
            str(lost),
        )
