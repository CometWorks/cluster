"""SE-2849: a restart where a node could load a player's ship before the World Authority's identity list arrived.

The body aboard was then not linked to its owner, who got the respawn screen while the body sat in the ship. The screen
fails the test even when it goes away again.
"""

from __future__ import annotations

import json
import os
import re
import time

from rotation_aboard_scenario import row, setup
from scenarios_core import CLIENT_ID, _character
from scenarios_wa_ops import _poll, _require, _try

#: How late the list reaches the nodes. Without the wait they load the ship within a second of Serving.
HOLD_S = 8
HOLD_ENV = "CLUSTER_TEST_IDENTITY_HOLD_MS"


def _outcome(bench, api) -> str | None:
    """The respawn screen as "screen", else the character's id once the client has one."""
    screens = _try(api.list_screens)
    if isinstance(screens, list) and any(
        s.get("type") == "MyGuiScreenMedicals" for s in screens
    ):
        return "screen"
    return str((_character(api) or {}).get("entityId") or "") or None


def p2_restart_identities(bench) -> None:
    """The player is seated in its ship before the restart and is back in the same body after it."""
    _, ship = setup(bench)
    _require(bench, "SETUP: the client's ship is a unit", bool(ship))
    body = row(bench)["Character"]
    time.sleep(8)  # the auto-save has the body aboard
    _require(bench, "SETUP: the cluster stopped cleanly", bench.cluster.stop(grace=240))
    bench.kill_client(CLIENT_ID)
    os.environ[HOLD_ENV] = str(HOLD_S * 1000)
    try:
        bench.cluster.start()
        bench.cluster.wait_ready(serving=True)
    finally:
        del os.environ[HOLD_ENV]
    node = _poll(lambda: row(bench).get("Node"), 60)
    log = (bench.run_root / f"{node}.log").read_text(errors="replace") if node else ""
    _require(
        bench,
        "SETUP: the identity list was held at the ship's node",
        "identity-list-hold: held" in log,
        str(node),
    )
    _require(
        bench,
        "SETUP: the ship's row names it before the login",
        row(bench).get("Carrier") == ship,
        json.dumps(row(bench)),
    )
    api = bench.start_client(CLIENT_ID)
    first = _poll(lambda: _outcome(bench, api), 120)
    character = _character(api) or {}
    bench.record(
        "login",
        {"body": body, "outcome": first, "character": character, "row": row(bench)},
    )
    bench.check(
        "the player is back in the body it left, no respawn screen",
        first == str(body),
        f"{first}, left {body}",
    )
    bench.check(
        "the player still sits in the ship",
        character.get("state") == "sitting" and row(bench).get("Carrier") == ship,
        json.dumps({"character": character.get("state"), "row": row(bench)})[:300],
    )
    # The login alone does not tell: a ship that changes its node for it links the body anew there.
    loads = re.findall(
        rf"body {body} loaded, owner known (\w+)",
        (bench.run_root / f"{node}.log").read_text(errors="replace"),
    )
    bench.check(
        "the node built the ship only once it knew the owner of the body aboard",
        bool(loads) and set(loads) == {"True"},
        f"{node}: owner known {loads}",
    )
    bench.exercised(
        route=f"seated on {node} -> restart, identity list {HOLD_S} s late -> login"
    )


SCENARIOS_IDENTITY_WAIT = {
    "P2-RESTART-IDENTITIES": (
        p2_restart_identities,
        "SE-2849: after a restart with the identity list late the player is back in its body",
        "2",
    ),
}
