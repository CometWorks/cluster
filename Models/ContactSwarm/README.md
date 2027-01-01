# Swarms on contact courses

Two units of different nodes on a contact course come onto one node before they touch (SE-3026). When each pair picked its
keeper by itself, a swarm of equal drones kept changing nodes, since a drone has another partner every few seconds
([SE-3476](https://tasks.cometworks.se/tasks/SE-3476)). Now three or more flying units linked by contact courses are a
swarm with one node for all its pairs. The model has three flying units (four in a manual run), none or one station, two
nodes in two regions (three in the runs below and a manual one), and at most one move by another rule or one change of a
node's load.

| State or action | Code |
| --- | --- |
| `at`, `grant`, `Arrive` | the owner and the grant of `GatewayRegistry.UnitOwner` |
| `course`, `Meet`, `Part` | `UnitContactCourse` on the places the nodes report |
| `links`, `Forget` | `_swarmLinks` in `ClusterRegistry/UnitSwarms.cs`; a link is forgotten `unit.contactQuietSeconds` after the course |
| `Group`, `InSwarm` | `UnitSwarms.Groups` and `MinUnits` |
| `SwarmNode`, `Better` | `UnitSwarms.NodeOf`, and the keepers in `FindSwarms` |
| `room`, `Load` | whether a node stays in `unit.nodeLoadUs` with the whole swarm |
| `BySwarm`, `Docks` | `SwarmMoves` and its `docks` |
| `ByPair` | `ContactPairs` in `UnitPlacement.cs`; the keeper is the station, else the unit with the lower number |
| `brought`, `Hold` | `_unitContacts` and `_swarmHeld` |
| `Other` | the nearest-player rule and spread |

| Property | Promise |
| --- | --- |
| `OneMove` (S1) | while a swarm keeps its units and its station, and no node's load changes, the contact rule moves each unit once at most |
| `PlayersStay` (S2) | a swarm without a station is not moved to a region none of its players is in, while one of them is elsewhere |
| `ComesTogether` (L1) | units of a swarm on a contact course that lasts end up on one node |

| Run | Leaves out | Fails |
| --- | --- | --- |
| `PerPair.cfg` | the swarm: the behavior before SE-3476 | `OneMove` |
| `RoomNow.cfg` | counting the whole swarm: a node has room until too many units are on it | `OneMove`: the swarm leaves the node it just filled |
| `NoHold.cfg` | the hold against the other rules | `OneMove`: another rule takes a unit out and the contact rule fetches it back |

Not modeled: the times, pairs that wait because a takeover would end too late (SE-3029), parked ships, pinned and summoned
units, a player's ship that only passes slower units and takes none of them along (SE-3055, self-test
`contact-swarm-passing`), the move of a whole swarm off a node over its budget, and two stations on two nodes, between
which a swarm still changes nodes.

Run `Models/check.sh ContactSwarm`, with `--all` for the manual runs: `StationMeets.cfg` checks `ComesTogether` with a
station, which takes some minutes. The largest run in CI, `Station.cfg`, has 1,676,178 distinct states; the largest manual
one, `FourUnits.cfg`, 2,739,396.
