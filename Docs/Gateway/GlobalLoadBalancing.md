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
| 1. one heavy unit | It is never moved by the balancer. Its node takes no balance plan, and the optimizer treats the node as closed. |
| 4. neighbours on its node | They are evacuated, biggest load first, to the least loaded node without a heavy unit. This passes no gate (tolerance, load floor, peak-drop), so the neighbours leave before the node saturates. Residence does not hold them. |
| 2. two heavy units on one node | The one with fewer clients that is not cooling down moves once (`heavy-split`), to an empty node if there is one, else to the least loaded node without a heavy unit. After that both are pinned. |
| 8. empty node | When the neighbours carry more clients than the heavy unit and an empty node is free, the heavy unit moves there instead (`heavy-dedicate`): fewer clients pay a migration. Otherwise the empty node is the first evacuation target. Hot spares stay outside placement until activated (HotSpareNodes.md). An activated spare, or a recycled node's replacement, is such an empty node. |
| 7. ping-pong | A heavy unit moved by a split, a dedicate or a drain is not moved again by the balancer for `HeavyCooldownSecondsPerClient` (60) x its clients seconds. No plan targets a heavy node, so an evacuated unit cannot come back. |
| 3. shrinks | Below `HeavyReleaseClients` it is released and balanced like any other unit. |
| 5. merges | In co-location the heavy side is home and the other side comes to it. When a merge creates a heavy unit (both sides, or neither alone), the side with more clients stays (equal: the lighter node), and the light units on that node are then evacuated. That is the cheap side of the cost model. A teleport keeps its own rule, and a HandoverBlocked side still wins. |
| 6. drains | Close-node, the drain catch-up and scale-in/recycle move a heavy unit once, to the recycled node's replacement or else the emptiest node without a heavy unit. Light units keep off that node unless an envelope neighbour is there. |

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

Both knobs are 0 in `new CostModel()` (every decision as before) and live-tunable through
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

## Saturated nodes ([SE-2388](https://tasks.cometworks.se/tasks/SE-2388), 2026-12-06)

On live octahedron-test, 2026-12-05 22:26Z, a drain put the AS2-BunkHouse base (partition
151387: about 190 grids, 1-2 pilots, 190-300k sim-us/s) on local-node-0. The node then read
1.03M-1.14M sim-us/s (sim 0.5-0.9) for 9 minutes. The base carried pilots, so under the
T-0074 client rule (`ClientBoundMaxMembers` 0 since T-0391) it was never a load unit. The
balancer pinned five 12-52k sim-us/s components off the node, and co-location pulled seven
small neighbours onto it because the base was the costlier side to move. The base left only
at 22:35:24Z, when the client split tipped and it moved as a client plan (gain 0.938).

`SaturatedNodeLoad` (deployed 1e6 sim-us/s, one game-thread second per second; 0 = off,
every decision as before) changes three things on a node at or above it:

- **Shed.** The client-bearing unit with the most load on a saturated node is a load unit.
  The pilots' own ships keep the T-0074 rule. The unit qualifies as a load move only if both
  hold, and otherwise stays the client move (or client-bound unit) it was:
  - the target stays below the load floor (`BalanceMinPeakLoad`, or `SaturatedNodeLoad`
    without a floor) with the unit's load scaled by the source's effective over measured
    load. A unit that is itself the slowness stays: alone on a node at sim 0.9 it reads 3.7x
    its measured load and would carry the saturation along, as the DF-683 hub did;
  - the load it takes off, over the mean node load, pays for its estimated lag at
    `ClientMinGainPerLagSecond` (0.01 per second), the bar a client move clears. SE-1134's
    Alpha Station (58k off a node reading 1.28M on 218k measured, a 15 s freeze for 3 pilots)
    reads 0.008 and stays; the AS2-BunkHouse base read 0.018-0.027.
- **Biggest first.** Load moves off a saturated node rank by the load they take off, not by
  load per second of estimated lag, and before every other load move. At 22:34Z node-0 read
  1.49M sim-us/s on 0.73M measured; the lag score picked a 33k unit there, the base was 277k.
- **No pull onto it.** Co-location leaves a neighbour where it is while its home node is
  saturated, the other node is not, and the pair is still outside the sync distance (the
  3000 m invariant). A pair that closes inside it co-locates at once. A pulled neighbour also
  kept the balancer from starting that pass (`RebalanceMayStart`).

Heavy components (`HeavyClients`) keep their pin: the saturation never makes one a load
unit. The other paces stay: one move per node per pass, the balance cooldown, the peak-drop
guard and the move budget. Scenario test: `--self-test saturated-shed`. Over 9 passes on the
SE-2386 shape the control leaves the base on the saturated node while it moves pebbles; the
fix sheds it on the first pass, onto a node that stays under the floor, and it stays there.
`--balance-replay` on the live node reports (post-commit lines) of 22:27:30Z, 22:29:30Z and
22:34Z moves the base off node-0 in each; the 0.3.49 planner moved 16-33k units instead.
