# Global load balancing (Viktor's 2026-08-24 design)

Replaces the pairwise heaviest-vs-lightest `ChooseBalanceMove` and every hard limit it
carried (`BalanceMaximumMovePcu`, `BalanceMinimumPcuGap`, `BalanceBandPercent`,
`BalanceImprovementMarginPercent`, `BalanceFreezeBudgetMs`, the majority-mover guard,
the ThreadLoad agreement gate). Design ruling, verbatim in substance:

> The cluster should pack PCU into the nodes, each around the average PCU of the
> cluster. Minimize moving (especially large) partitions - moves cause player-visible
> lag plus CPU/memory cost. No hard-coded limits on anything: they cannot be tuned in
> the generic case. The cluster always converges to a "good enough" assignment;
> partitions move only when the gain in PCU balance is expected to lower the risk of
> simspeed drops on the most loaded node relative to the average of the others. The
> ONLY tunable is the acceptable risk level at which partitions stop moving.

## Mechanism

1. **Global view, not a pair.** Every pass with no co-location work pending, compute
   each serving node's PCU load. Let `H` be the most loaded node and `m` the mean PCU
   of the others. The relative excess `e = (L_H - m) / max(m, 1)` is the risk proxy for
   "simspeed-drop risk on the most loaded node vs the average of the others".
2. **The single tunable**: `BalanceRiskTolerance` (cost-model JSON, ops-overridable).
   While `e <= tolerance` nothing moves - converged, good enough. There is no other
   gate: no size caps, no absolute PCU floors, no freeze ceilings.
3. **Unit of movement is the envelope component** (co-location invariant: partitions
   inside one another's envelope must share a node). Candidates: every component on
   `H`, to every other serving node - any size. #1304: the planner groups at the
   co-location ENGAGE distance (`ColocationEngageFraction` x envelope, 3500 m deployed),
   not the envelope, so a lane chain linked at 3.5-4 km is several units. A unit moved
   away leaves only cross-node pairs co-location does not engage on (it engages below
   the same distance), so the move is not dragged back. At fraction 1.0 the units are
   the envelope components.
4. **Selection minimizes peak PCU per unit of lag**: a candidate must strictly lower
   the cluster's peak PCU; among those, the one with the highest
   `(peak reduction) / (estimated migration lag)` wins. Migration lag is the §7.5 cost
   model's freeze estimate (bytes + measured per-entity commit stall) plus the client
   switch term, summed over the component's members. Large partitions are therefore
   moved LAST and only when nothing cheaper achieves the balance - emergent from the
   pricing, not from a cap. When only a giant reduces the peak and `e` is still above
   tolerance, the giant moves: all partitions remain moveable.
5. **Execution is a pinned migration, not a one-shot transfer.** Initiating a
   rebalance pins every member of the chosen component to the target node
   (`_balanceMigrations`). The co-location pass carries the units holding a pinned
   member, not the rest of their envelope component (#1304). The co-location pass consults the pins when deciding a
   component's home, so it CARRIES the migration member-by-member (reason
   `balance-migration`) instead of dragging the first mover back - this retires the
   old majority-mover guard, which existed only because a minority-first move could
   not flip the pairwise home. Real envelope violations still preempt migration moves
   (migration urgency is floored at the envelope). Pins renew on progress and expire
   (180 s without progress) so a dead migration reverts to normal cost-based homing.
6. **Pacing**: one migration is INITIATED per `BalanceCooldownSeconds`; the member
   moves ride the ordinary one-transfer-per-pass co-location loop (§7.3 sequential
   freezes).

## What this fixes (w23 measurements)

- Two ~79k space-area components stuck on a 595k node behind the majority guard
  (findings/node2-imbalance-two-blockers-not-the-margin.md) - now migratable.
- The 1204-PCU pebble churn (73% retraction) stays dead: a pebble cannot strictly
  lower the peak by a competitive amount, and below tolerance nothing moves at all.
- The consolidated 292k/324-entity blob partition is no longer categorically frozen
  by a 5 s budget: it moves when it is the only way to reduce the peak, priced last.

## Calibration

`BalanceRiskTolerance` default 0.25 (the hottest node may exceed the mean of the
others by 25% before movement is warranted). The cost model's freeze coefficients
(`FrozenMsPerByte`, `FreezeMsPerEntity`, `StallFloorEntities`, `GammaPerSwitch`)
price the lag side; they are measured calibration, not limits - nothing is refused by
them, only ordered.

## The approximate placement optimizer (2026-08-24, second round)

Viktor: "We need some approximate optimizer for this, at least during startup. It can
be stochastic, does not have to be exact." `OptimizePlacement` treats the cluster as
bin packing: envelope components are indivisible bag items with a home bag and a
priced inter-bag move; no stacking order. Multi-start jittered-LPT plus relocate/swap
local search, fixed seed (same inputs, same plan). Objective, lexicographic: an
assignment inside the tolerance is *good enough* and the cheapest one wins; otherwise
lowest peak, then cheapest, then most spread (the emptier-target rule generalized).

Two modes over `ChooseRebalancePlans`:

- **Idle cluster (zero clients - startup, the nightly window)**: the whole optimal
  reassignment pins at once and the trains run unpaced. Nobody is playing, so pacing
  protects no one; startup imbalance converges in one pass instead of one component
  per minute. This is "choose a good balance right at startup" implemented as instant
  convergence - initial claim order stays player-priority-driven and warm nodes still
  reload their own worlds (the cheapest load path).
- **Live (clients connected)**: unchanged pacing and strict-peak-lowering, the
  optimizer supplying the target.

**Achievable-optimum gate** - the second use of the same single tunable: the balancer
idles when the current excess is within `BalanceRiskTolerance` of the OPTIMAL
assignment's excess. A world whose mass is one atomic component keeps its excess far
above tolerance forever; without this gate the balancer sheds 1204-PCU pebbles once a
minute at the floor (w23 17:01) for gains nobody can feel.

Balance initiation also waits for recovery to drain (`GatewayRegistry.RecoveryPending`)
so cold-start plans are made against the cluster's real shape, and migration pins renew
on ANY member progress so multi-target full plans cannot starve a train's pins.

The remaining floor is partition membership itself: see
cluster-regression/findings/blob-atomicity-is-a-bounding-sphere-artifact.md - the w23
"atomic" 422k blob is three >=4km-separated content clusters glued by inflated
bounding spheres; a server-side membership split is the lever the optimizer cannot
reach.

## Heavy components ([DF-683](https://tasks.cometworks.se/tasks/1454), 2026-10-23)

Viktor's rule: the balancer must not move a partition with many online players. The move
stalls every one of them and relieves nothing, because the cost travels with the
partition. Observed in [DF-488](https://tasks.cometworks.se/tasks/1191) run 2 (octahedron-1191e, hub phase 2026-10-22): the Alpha hub
was one anchored partition with 58-74 clients and ~400k sim-us/s. Its node ran at sim
~0.97, so `EffectiveNodeLoad` read ~1.03M for that node, with ~600k of it unattributed
overhead fixed to the node. The planner moved the hub off the "slow node" (kind client,
estimated lag 36-38 s), the next node became the slow one, and the hub was moved again on
every pass the residence allowed (17 moves in run 2).

**Heavy.** A balance unit (the planner's units, `Components(units: true)`) is heavy while
it carries at least `HeavyClients` clients (deployed 30). It stays heavy until its clients
drop below `HeavyReleaseClients` (deployed 20), so a crowd that comes and goes does not
flip the rule on every pass. `0` turns the feature off, and every decision is then
bit-identical to the planner without it. The gateway latches the set once per pass
(`DirectGateway.UpdateHeavy`), logs `Heavy component pinned on ...` and
`Heavy component released on ...`, and publishes it in `GET /balance/status` (`heavy`,
`heavyClients`, `heavyReleaseClients`).

**What the balancer does around a heavy unit** (`PlanHeavyMoves`, ahead of every gate, one
move per node per pass, node-disjoint like every paced plan):

| Case | Rule |
|---|---|
| 1. one heavy unit | The load optimizer keeps it in place and treats its node as closed. The region tier checks the human count separately (see Region affinity below). |
| 4. neighbours on its node | They are evacuated, biggest load first, to the least loaded node without a heavy unit. This passes no gate (tolerance, load floor, peak-drop), so the neighbours leave before the node saturates. Residence does not hold them. |
| 2. two heavy units on one node | The one with fewer clients that is not cooling down moves once (`heavy-split`), to an empty node if there is one, else to the least loaded node without a heavy unit. After that both are pinned. |
| 8. empty node | When the neighbours carry more clients than the heavy unit and an empty node is free, the heavy unit moves there instead (`heavy-dedicate`): fewer clients pay a migration. Otherwise the empty node is the first evacuation target. Hot spares stay outside placement until activated (HotSpareNodes.md). An activated spare, or a recycled node's replacement, is such an empty node. |
| 7. ping-pong | A heavy split, dedicated placement, regional move or drain starts a cooldown of `HeavyCooldownSecondsPerClient` (60) seconds per client, including bots. Both the heavy and regional planners wait for it to expire before moving the heavy unit again. |
| 3. shrinks | Below `HeavyReleaseClients` it is released and balanced like any other unit. |
| 5. merges | In co-location the heavy side is home and the other side comes to it. When a merge creates a heavy unit (both sides, or neither alone), the side with more clients stays (equal: the lighter node), and the light units on that node are then evacuated. That is the cheap side of the cost model. A teleport keeps its own rule, and a HandoverBlocked side still wins. |
| 6. drains and regional moves | Close-node, drain catch-up and scale-in/recycle move a heavy unit to the replacement or the emptiest node without a heavy unit. A regional move requires an empty destination and waits if none is available. |

A free offline load (no node named) avoids heavy nodes while another node can take it. A
hub node holds few partitions, so the fewest-partitions rule used to pick it.

The kinds show in the pin log as `kind evacuate`, `kind heavy-split` and
`kind heavy-dedicate`. Scenario tests: `--self-test balance-heavy-*` (control, pin, split,
release, early, merge, drain, spare). `balance-heavy-pin` replays the DF-488 hub shape: over 60
passes the control moves the hub 54 times (3240 client migrations), while the heavy rule
moves it 0 times and evacuates its 3 neighbours (1 client migration).

This does not split the hub. A hub too big for one node's game thread stays at that node's
knee. [DF-669](https://tasks.cometworks.se/tasks/1436) is the complementary fix, splitting an indivisible hub partition.

## One-sample sim-ratio dips ([SE-1134](https://tasks.cometworks.se/tasks/2032), 2026-11-06)

`EffectiveNodeLoad` charges a node at least 1e6 / `simulationRatio` once the ratio is under
0.98. On octahedron-test (cluster 0.2.7) the nodes measured 5k-405k sim-us/s and ran at
1.00-1.02, but a single hitch sample of 0.72-0.92 read as 1.03M-1.49M: over the 800k load
floor and a 6x excess in one pass. The gateway pinned 36 balance migrations in 65 minutes,
one every 1.8 minutes, Alpha Station's partition with 3 players among them (gain 0.042 for
an estimated 15 s freeze). A migration's own freeze dips the next node, so the spikes moved
from node to node.

- **Sustained ratio** (`SimRatioSustainSeconds`, deployed 10). The automatic pass reads a
  node's ratio as 1 until it has stayed under 0.98 for that long, then as the mildest
  ratio of the window (`DirectGateway.SustainRatios`). A healthy sample, or a gap in the
  samples longer than the window, starts over. Everything after the report collection reads
  the sustained value: the balancer, scale-in, drains and the balance load in `/diag`.
- **Client move gain** (`ClientMinGainPerLagSecond`, deployed 0.01). A paced client move
  qualifies only if its gain (overload reduction over the mean node load, the pin log's
  `gain=`) is at least this much per second of its estimated migration lag. Counted with
  the min-gain skips.
- **Long client moves** (`ClientLagKneeSeconds`, deployed 15; SE-2581). Past the knee the
  rate above grows with the lag: a move of L seconds must gain
  `ClientMinGainPerLagSecond` x L x max(1, L / knee) (`CostModel.ClientGainRequired`).
  On octahedron-test 0.3.53-0.3.64 the balancer moved the whole Moon partition (~250
  members, 2-10 clients, 50-70 s estimated lag, a 9-17 s freeze for everyone aboard) every
  30-120 minutes for a gain of 0.85-1.9, which clears the linear bar: its load is most of its
  node's, so the move carries the peak to the target, and co-location piles the next
  neighbours onto it there. `--balance-replay --decisions` over the gateway logs of
  2026-12-07 to 12-10 with the gateway's own loads (`--assume-sustained`): of the 54 client
  pins with 45 s or more of lag, the knee refuses 53, and of the other 368 it refuses 15,
  all of 17-45 s. `ClientMinGainPerLagSecond` 0.03 without the knee refused 48 and 236.
  0 = the linear rule. Self-test: `balance-client-lag-knee`.
- **HandoverBlocked backoff.** A node that aborts an import on a residual names the
  top-level entities the residual paths are in (`residual-entities=`), and the block keeps
  them. A split, merge or transfer that leaves one of them in the partition keeps the
  backoff (`handover backoff kept ... residual entity ... is still in it`); only one that
  takes them out releases it. A block without entities (an older node) is released as
  before.
- **A target that dies importing** (SE-1583). When reconciliation gives up an uncommitted
  handover because its target incarnation is gone, it counts as one abort with the
  signature `target-died`. The second one in a row blocks the partition like any
  same-signature abort, so it stays on its source with the usual backoff instead of
  being offered to the next node. On 2026-11-15 one partition stopped seven nodes in
  five minutes this way.

These knobs are 0 in `new CostModel()` (every decision as before) and live-tunable through
`POST /balance/cost-model`. `--balance-replay --decisions LOG` re-decides a gateway log's
pins under a model: the SE-1130 log's 36 pins in 23:10Z-00:15Z all fall under the floor
with the sustain, and fix 2 alone refuses 5 of them, Alpha's among them.

## Region affinity ([SE-2195](https://tasks.cometworks.se/tasks/SE-2195), 2026-12-03)

With region relays (SE-2194) a cluster spans hosts in more than one region. `Plan/MultiRegion.md`
§6 in clustering-plan is the design; this is how the balancer applies it.

A unit (a partition's envelope component) wants a region by
`want(r) = players who joined through r's relay + W x the PCU share of owners whose home is r`.
sebot bots (Steam ids 76561202000000000 to 76561202999999999) count for nothing. The node
reports each partition's top 4 owners as `owners: [[steamId, pcu]]`, by the first big owner
of each grid. A player's home region is where they played the most minutes, with a 14-day
half-life, kept in `<registry>/player-regions.json`. A node's region is its host's `region`
from the hosts file; without one it is the main relay's region.

The region tier runs at the start of each balance pass, without the balance cooldown. A unit
moves to its preferred region only when all three hold:

1. `want(preferred) - want(current) >= RegionHysteresis` (a tie never moves);
2. it has preferred that region without a break for `RegionConfirmSeconds`;
3. no member made a region move in the last `RegionMinDwellSeconds`.

The region tier applies the heavy release threshold (20 by default) across the whole unit.
It excludes the same bot IDs as the region score. One US player with 19 EU bots can move
to the US, while 20 human players stay put. Transfer costs and ordinary load balancing
still count all clients.

When the load planner classifies the unit as heavy (30 clients, including bots, until it
drops below 20), the region planner requires a destination with no PCU and no clients.
Otherwise the next load pass would evacuate the neighbors. A player with 35 bots can
move to an empty US node. All 36 clients count toward the 36-minute heavy cooldown,
which runs alongside the 10-minute regional dwell.

The move goes to the least loaded node of that region that is not busy or heavy, at most one
move per region pair and per node per pass, and not if it raises the peak above the floor and
the risk tolerance. Region moves are pinned like the other balance moves, and their nodes sit
out the pass's paced moves.

The load tiers see the region as a cost: moving a unit out of a region it wants more than the
target region costs `RegionMsPerPlayer x (want(here) - want(target))` ms. Moving toward a region
earns nothing, so a load move never makes a region move on its own, and an overloaded host
still sheds once its overload outweighs the cost. A load or idle move that crosses regions
starts the dwell too.

| CostModel field | `new CostModel()` | `Deployed()` |
| --- | --- | --- |
| `RegionMsPerPlayer` | 0 (off) | 10000 |
| `RegionOwnerWeight` (W) | 0 | 0.5 |
| `RegionHysteresis` (H) | 0 | 0.5 |
| `RegionConfirmSeconds` (D) | 0 | 120 |
| `RegionMinDwellSeconds` (M) | 0 | 600 |
| `RegionIgnoreClientIdsFrom`/`To` | sebot range | sebot range |
| `RegionKeepPlayers` | false | false |
| `RegionKeepPlayersMaxLoad` | 900000 | 900000 |

`RegionKeepPlayers` ([SE-2268](https://tasks.cometworks.se/tasks/SE-2268)) makes own-region
handovers rarer. A handover between two nodes of a region host freezes a region player for about
five link round trips, about 1.3 s at 220 ms. With the option on, the load, client and idle tiers
don't move a unit with a player aboard off a node outside the home region. Bots in the ignore
range don't count as players. The exception is a node whose load is above
`RegionKeepPlayersMaxLoad`, in the pass's load unit, which counts a sim-ratio dip. The limit is
absolute, not relative to the mean, because a load move already needs its source above the mean
by the balance gate. Co-location, heavy moves and the region tier still move the unit. With one
serving node on the region host there are no own-region handovers at all.

With one region the tier and the cost term do nothing. W below one player means an online
player always beats an absent owner: a lone visitor gets an empty base after D, and it
returns to its owners' region once empty, after M. While the owner plays there, the visitor
does not move it (1 + W against 1).

Each region move logs `Region move: unit [ids] to<-from, source->target, want ..., confirmed
N s, with players|empty, ...`. `GET /admin/v1/regions` serves per region the players online
by ingress region, the cross-region players (playing on a node of another region), the
region moves of the last hour and the relay's state, per region relay its link, and the
totals `regionMoves`, `regionMovesWithPlayers` and `crossRegionPairs`.

Self-test sections: `region-want`, `region-tier`, `region-overload`, `player-regions`,
`region-scenario` (real main and region gateway-rs, the Gateway's own region pass on a
simulated clock, D 6 s and M 30 s), and `region-replay`, which replays the SE-2191 presence
recording through the region tier when `REGION_REPLAY` names its `grid.json` files.

## Co-location under the load floor ([SE-2459](https://tasks.cometworks.se/tasks/SE-2459), 2026-12-07)

On live Octahedron (0.3.50) a balance migration moved the Kosher base (266k sim-us/s) onto local-node-4 at 174k. Co-location then pulled the four partitions that had been homed with it on local-node-6 after it within 30 s, at envelope gaps of 3300-3490 m. Node-4 went to 1.05M sim-us/s and its sim speed dropped to 0.85.

Co-location now has a capacity guard ([SE-1558](https://tasks.cometworks.se/tasks/SE-1558)). When the home node's load plus every member of the component still to come over reaches `BalanceMinPeakLoad` (800k), a member stays on its node while its gap is at least the sync distance (3000 m). Inside the sync distance it co-locates as before, since that is the invariant. The home load is the higher of the smoothed load and the latest report, because the smoothed load lags an import. Nothing moves in place of a held member: the guard prefers leaving the group split across two nodes to moving more. The Gateway logs `Co-location held by the load floor` when the held set changes. `BalanceMinPeakLoad` 0 turns the guard off.

## Offline home joins ([SE-2774](https://tasks.cometworks.se/tasks/SE-2774))

The Gateway normally assigns an offline home to the eligible node with the fewest
partitions. A fresh request counts as one partition before its node claims it.
The next tie breaker, `ProjectedLoad`, counts members. A single station can have
many clients and still count as just one partition.

Set `CLUSTER_JOIN_RESERVATIONS=1` on a test Gateway to compare a different rule.
For joins with no named destination, keep only nodes tied at the lowest total
expected work. Even a difference of 1 sim-us/s decides placement. Partition
count, member count and node ID break exact ties, in that order. Host preference,
heavy node exclusions, approaches, radio and laser requests, recovery claims
and migration policy stay the same.

For each owned partition or pending request, use a positive simulation cost
from the latest complete report (up to 15 seconds old). Otherwise use
`LastSimLoadUs`, which the Gateway saves only when it creates the offline
row, from a report subject to the same age limit. Any positive cost replaces
the estimate of 1,000 sim-us/s per member (minimum one member). The saved
cost can reflect an idle partition and fall well below that estimate.

Reserve at least 10,000 sim-us/s per distinct client, including retries still
waiting for their home. A fresh join request counts as at least one client
even without a client ID. A pending load for another reason with no clients
has no such floor, so the idle cost can understate its work. Both estimates
are experimental. A claim takes over its request's charge. An unclaimed
request expires after 60 seconds without a refresh.

Each `NoteJoin` poll while the home is offline renews that client's entry
for 60 seconds. Loading, disconnecting or giving up after a failed claim
doesn't clear it early. The entry can still raise the client floor on an
owned or requested partition. A client already in the report counts once.
The Gateway charges nothing for a partition without an owner or a fresh request.
The Gateway keeps `_waitingJoins` in memory only. A restart or failover can
undercount waiting clients until they retry, appear in a report or reach the
end of their original 60-second window.

The first heartbeat with members removes the offline row and its stored cost.
If that heartbeat precedes the next complete report, the Gateway uses the
member and client estimates until it sees a measurement for the new owner.

Run `dotnet run --project ClusterRegistry -- --self-test join-reservations` for
a replay of the December 14 claim order. Before nodes 5 and 3 began serving,
each of the other four regular nodes had recovered eight partitions with
zero members. The deployed rule counts all eight. With all six nodes
eligible, the next eleven joins went to nodes 5 and 3 in the same order
as the original run.

The replay uses the member counts the nodes loaded and approximates the
heartbeat load between claims. Later reports supply client counts and
simulation costs, including the prior costs for the warm replay. The peak
is the largest sum of join costs on one node. The original logs lack
the full eligibility sets. The Gateway now logs them under `join placement`.
