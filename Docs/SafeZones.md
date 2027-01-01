# Safe zones of safe zone blocks

A safe zone block's zone is a separate entity. The cluster carries it inside the block's object builder, so it
moves with the block through flips, unit saves, offline units and a keep-world deploy (`BlockSafeZones`). Admin safe zones have no block and are World Authority state (`AdminSafeZones`).

## Protection across nodes

The node simulating the block owns the zone and pays upkeep. At a flip the source closes the grid
and the receiver rebuilds it from the final builder. A shadow or a ghost never restores that zone.

The owner sends the active zone's settings and position in its safe zone report. Creation,
removal and edits trigger a report, at most one per 100 ms. A report also goes out once a second.
It carries only the settings that changed since the report before it. With nothing changed it
holds just the revision number. The World Authority passes changes on in the same form. If two
nodes report the block during a move, receivers prefer the higher unit epoch. Report expiry on
the World Authority is 30 seconds.

Each report names the revision it builds on. When the World Authority doesn't have that one, because
it restarted or a report was lost, it asks for a full report (`Want`). A node that finds a gap asks the
World Authority for a snapshot. The first report after a node or World Authority restart is always full.
One report carries at most 128 KiB of zone settings, or a single zone's settings when those are larger.
The rest follows in the next reports, also after a full one. Until then `Blocks` lists those zones, and
receivers keep the settings they have for them, so no copy closes. A node reports up to 4,096 zones. A
zone with more than 256 KiB of settings is counted, but other nodes don't enforce it; its node logs that
once.

While the World Authority can't send, only its last publish waits for the link. A publish that takes the
place of a waiting one therefore carries everything (`All`), and nodes drop the origins it doesn't list.

A new World Authority starts without reports. A node that gets its snapshot before the owners have
reported closes its copies, and opens them again after the next reports, about a second later.

A node near the zone creates a local, unsaved copy with its own entity ID. The copy enforces
the owner's rules with the game's normal safe zone checks. It has no separate upkeep or ledger
entry. The range is the greater of the world's sync distance and `unit.wakeMeters`, measured
from the zone to a local player or a simulated unit. The node rechecks range every half second
and applies new settings on receipt. Turning the block off withdraws the copies. Admin zones
continue to use `AdminSafeZones`.

Clients get a copy under the owner's zone ID, so they keep the zone on their screen when they change nodes (see
"Keeping the client's view" in `GhostGrids.md`). A node that has only the copy refuses a client's change to it.

At a flip the source's zone closes with its grid. Until the source holds a copy of the target's zone,
players still on the source are unprotected: the target has to build the unit, power the zone and
report it. This takes one to two seconds.

## Overlapping zones

Vanilla doesn't switch a zone on, or enlarge it, when it would overlap another zone. The copies count
in that check, so this also holds for zones on two nodes. It fails when the other node has no copy, and
then both zones can come on and stay on:

- Both were switched on within the same few hundred milliseconds.
- The first zone waits for power after a flip, a load or a restart. It is off meanwhile and isn't
  reported. There is no limit on that wait.
- The first zone's node has been down for more than 30 seconds, or its unit is offline.

In the last two cases the first zone comes back on without a check, as described next.

A zone that was on comes back on after a flip, a load or a restart without that check. A vanilla world
load doesn't check either. With the check, a copy of the neighbor's zone would leave the station
unprotected. Clients also run it when they get a change, so an overlapping zone is replicated to them
again as a new entity (`BlockZoneReplicas.Apply`).

## What the block's builder carries

| Mod storage key | Content | Written from |
|---|---|---|
| `5c1a0231-…` | the zone's builder, to create the zone again where it is missing | the live zone, at every save |
| `5c1a1997-…` | the settings the players set | a client's request that changed the zone |

The second entry holds the access types, the allowed actions, the player, faction and grid lists, the shape,
radius, size, color, texture and visibility. The enabled state is not in it: a zone that is off because the
block ran out of zone chips or power has not lost its settings. A block without the entry takes the live
zone's settings the first time it is checked, so damage done before this was deployed is not detected. A
pasted or blueprinted block starts a new entry.

## Faction lists

Vanilla keeps a zone's faction list as `MyFaction` objects and matches them by reference. A World Authority
faction snapshot is applied by `MyFactionCollectionPatch.ReplaceLocally`, which keeps the object of every
faction the node already had (`KeepObjects`, SE-2006) and then points every zone's list at the current objects
(`SafeZoneFactions.Rebind`), for a faction that is new to the node. A faction id the node cannot
resolve yet stays with the zone and its builder, and joins the list when the faction arrives.

## Counting zones over the cluster

`SafeZoneLedgerService` lists every safe zone block whose zone is on, for a plugin that caps them per player or
faction (Octahedron, SE-2477). A zone is on while its block has one (`SafeZoneEntityId`), activating or waiting for
power included; admin zones are left out. Each regular node reports its zones once a second, `{i, o, b, x, y, z}` =
block, owner, builder and the zone's center rounded to a meter. The World Authority adds the zones the offline units had on when they parked (their ledgers, see
[GhostGrids.md, "Units in the cluster services"](GhostGrids.md#units-in-the-cluster-services)) under the origin
`offline:partitions` (the name stays for older nodes), and replicates the merge like the PCU ledger.

A plugin reads it by reflection: `Remote()` gives the zones at the other nodes and offline, once per block,
`RemoteCenters()` the same with each zone's center (SE-3048), and
`Known` is false on a node that has no merge yet. It counts its own node's zones live. A zone two nodes report
during a flip, or a node and an offline unit's ledger while the unit loads, counts once. The ledger of a unit that
went offline under a build without centers gets the center of the unit's largest grid until the unit loads again; a
center is null where that is missing too. The merge can be a report
cycle late, so a zone switched on at another node in the last second or two may be missing.

## Log lines

All are written by the node that holds the block, to its game log and its console.

| Line | Meaning |
|---|---|
| `safe zone settings drift block= zone= grid= owner= at= fields=` | The live zone differs from what the players set. `fields` lists each one as `name: set -> live`. `at` is `save`, `restore`, `create`, `factions` or `edit`: where it was noticed. Logged once per node for a given difference; the entry is left as it was, so the next node that holds the block reports it too. |
| `safe zone settings reapplied block= zone= fields=` | Vanilla created the zone again and skipped its kept settings, because the zone collides with another one. The cluster applied them. |
| `safe zone waits for factions zone= block= factions=` | The zone lists faction ids this node does not know. They are kept and resolved later. |
| `safe zone restored block= zone= enabled=` | The zone was created from the block's builder after a flip, a unit load or a restart. |
| `safe zone not restored block= zone=: …` | That creation failed. The block keeps its entry. |
| `safe zone went off block= zone= grid= owner= paidS= reason=` | The block took its zone away. `paidS` is the paid zone time left in seconds. The owner gets the reason in chat. An unknown reason has the call stack. |
| `safe zone stays off …`, `safe zone is still off …` | A zone that came with the block was not switched on again, or has waited for power for 10 seconds. |
| `safe zone was not switched on …`, `safe zone is not starting …` | A player's switch came to nothing, or made a zone that doesn't start. The player gets the reason in chat. |
| `safe zone switched on …`, `safe zone switched off …` | A player's switch worked. |

A `drift` line means something other than a player changed the zone: a cluster or game defect, or a mod that
updates zones directly. `factionObjects: stale` in `fields` means the faction list holds objects the faction
collection no longer has, which is what a missed rebind looks like.

The regression test is `P3-BLK-05` in `Test/scenarios_blocks.py`. `Test/unit_zones_scenario.py` (P2-UNIT-ZONES)
covers overlapping zones, lost reports, reports in parts, expired reports and the size of the reports, and the self-test section `block-zone-report`
the report sequence. The ledger's offline part is the `offline-safezone` case of `Test/unit_services_scenario.py`
(P2-UNIT-SERVICES).
