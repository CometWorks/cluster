# Units kept loaded with nobody near

Placement unloads a unit nobody is near, unless its owner is online and can use it from afar: it has power and a
programmable block, remote control or antenna ([SE-3262](https://tasks.cometworks.se/tasks/SE-3262)). This model checks the
plan that decides which of those run and where, for one player with four units on two nodes: one with the owner's word in
its name, two with a script or remote control and one with only an antenna. That is also their order, the first highest.

| State or action | Code |
| --- | --- |
| `at` | the node a unit is loaded on, or `off`: `KeepUnit.Node` in `ClusterRegistry/UnitKeeper.cs` |
| `other`, `slow` | the load of everything else on a node, and whether the node is below `unit.keepSlowSim` too often |
| `perPlayer`, `perHost`, `online` | `unit.keepPerPlayer`, `unit.keepPerHost`, and whether the owner is connected |
| `fresh` | the units that came to their node within `unit.spreadSeconds`, whose grids it may still be building: `KeepUnit.Arrived` |
| `recent` | those and the units that came within `unit.loadMoveQuietSeconds`: a move would build them again |
| `World` | players and other units load a node, a node gets slow or fast, an administrator changes a limit, the owner comes or goes |
| `Start` | `UnitKeeper.Plan`, the offline units: `Best` and `Room` |
| `MakeRoom` | a unit pauses for a higher one: `MakeRoom` |
| `Squeeze` | a node over its budget moves units to one with room; a slow one moves or pauses them. Both leave a `fresh` unit where it is, and neither moves a `recent` one: a node over its budget gives away the higher ones instead (`Stays`), a slow node pauses it |
| `Settled` | the unit has been on its node for `unit.spreadSeconds`, and its building cost is out of the load. The node's own wait, `Watch.OverSince`, is as long |
| `Calm` | `unit.loadMoveQuietSeconds` are over |
| `Trim` | what is over a lowered limit unloads: `Allowed` |
| `Unload` | placement's rule for idle units, once nothing keeps the unit |

`Fixed.cfg` checks that a unit leaves a node only after all lower ones there that may move (`NamedLast`), that a node over its
budget can give away a unit that has been there for long, whatever came after it (`GivesAway`), that it moves only off a node
that is slow or over its budget without the cost of building grids, and not soon after it came (`MovesForLoad`), that a unit starts
only on a node with room that keeps up, that the limits hold, that a slow node ends up with none, that everything unloads
after the log-off, that the unit with the word runs whenever a node could take it, and that the plan comes to rest once
the world is quiet.

| Run | Leaves out | Fails |
| --- | --- | --- |
| `NoMargin.cfg` | the margin between the load up to which a node takes units (85%) and the one at which it moves them | `Settles`: units go back and forth |
| `SlowStarts.cfg` | the condition that a node keeps up before it takes a unit | `Settles`: a unit starts and pauses in turn |
| `AnyFirst.cfg` | the order when a node gives up units | `NamedLast` |
| `NoReserve.cfg` | the precedence for the room just made | `NamedRun`: another unit takes it, again and again |
| `NoWait.cfg` | the wait after a unit came to a node | `MovesForLoad`: the unit moves on because its new node builds it ([SE-3335](https://tasks.cometworks.se/tasks/SE-3335)) |
| `NoQuiet.cfg` | the longer wait before it moves on | `MovesForLoad`: the unit moves again as soon as its node has built it ([SE-3358](https://tasks.cometworks.se/tasks/SE-3358)) |
| `AllWait.cfg` | the exception for the higher ones | `GivesAway`: a new unit keeps the others on a node over its budget |

Not modeled: the window, the steps, the cooldown and the time a started unit keeps its place, a node that keeps up only without the units it takes, memory (it acts
like a slow node, except that the plan doesn't wait for a `fresh` or `recent` unit), several players, units a player is near, and the unload and grant themselves, which are in
[GhostFlip](../GhostFlip/README.md). The self-test `unit-keeper` runs the plan for hours against nodes whose speed
falls with their load and covers all of these but the last.

## SentAway

`SentAway.tla` has one unit, which load moves from node A to node B, and its player, who stays on A and then comes nearer
([SE-3364](https://tasks.cometworks.se/tasks/SE-3364)). It covers `DirectGateway.StaysAway` in
`ClusterRegistry/UnitGroupMoves.cs`.

| Model | Code |
|---|---|
| `gap` | the player is beyond the near range (`UnitSpread.NearOf`), within it, or in reach (`unit.contactMeters`, `unit.contactSeconds`) |
| `over` | A is too slow (`UnitKeeper.TooSlow`), or would be over `unit.nodeLoadUs` with the unit |
| `sent` | the unit's last grant was for load: `_unitSentAway` |
| `recent` | `unit.loadMoveQuietSeconds` aren't over: `LoadMoveWaits` |
| `Spread`, `Pull` | the spread and the nearest player's rule of `DirectGateway.DecideUnit` |

`SentAway.cfg` checks that the unit doesn't go straight back to a node that still has too much (`NoReturn`), that a unit in
reach may come at once (`Touch`), that a player who stays near gets it in the end (`NearGets`) and that it comes to rest.

| Defect | Without | Violates |
|---|---|---|
| `NoStay.cfg` | the wait | `NoReturn` |
| `NoReach.cfg` | the exception for a player in reach | `Touch` |
| `NoEnd.cfg` | the end of the wait | `NearGets` |

Not modeled: contact courses (see [ContactSwarm](../ContactSwarm/README.md)), pins, summonses and retiring nodes, which move the unit whatever this rule says.
Nor the player's speed: a ship at `unit.passMps` or more goes to the unit's node instead of getting the unit (SE-3055).
The player here is slower than that.

Run `Models/check.sh KeepRunning`. The guarded runs have 560,663 and 118 distinct states.
