# SaveCatalog model

`SaveCatalog.tla` models the save catalog of the Gateway registry: how a partition save is
registered and fenced, the lineage of splits, merges and member transfers, the covering set a
recovery loads, and retention. Entities are bare ids, a save is the member set it holds. Leases and
zombies belong to the node lifecycle model (Models 2), the handover transaction to
[Handover](../Handover/README.md), a Gateway restart to the cluster phases model (Models 5).

The model found three defects, listed under [Findings](#findings): the cover was cut by the cluster
time the nodes stamp, and that order can differ from the order the registry applied the records in
(SE-2332, fixed: it is cut by generations now); a grid stored in the Hangar beside a player who dies before the next save comes back with the
partition's recovery (SE-2458); a grid stored while its partition is frozen for a handover came
back with the handover (SE-2466, fixed).

## Sources

- `clustering-plan/Plan/Persistence.md` §5.1 to §5.4, §5.6, §8.2 (invariants 1, 2 and 4), §8.3
- `clustering-plan/Plan/Partitioning.md` §3.5 (split and merge bookkeeping)
- `Docs/Gateway/StateDurability.md`
- `ClusterRegistry/GatewayRegistry.cs`: `RegisterSave`, `SaveContentConflictException`,
  `RequireNewerSequence`, `ApplyLineage`,
  `IsTransfer`, `ResolveCover`, `EnterCoverHop`, `Newest`, `NewestForRecovery`, `OutputGeneration`,
  `ClaimRecoveries`, `PlanRetention`, `AcknowledgeDelete`, `ReleaseOwnership`, `RegisterHolder`
- `ClusterRegistry/CoverHistory.cs` and `GatewayRegistry.HistoryFor` provide the split and merge ranges for `EnterCoverHop`.
- `ClusterRegistry/DirectGateway.cs`: `TeeCatalogued`
- `Shared/Cluster/PartitionPersistence.cs`: `QueueCaptured`, `QueueHandoverTeeAsync`, `WriteLoop`,
  `ReconcileSaveState`, `ApplyTopology`, `LoadRecovery`, `RecoveryLoading`
- `Shared/Cluster/SaveSequencePolicy.cs`: `AfterSave`, `Resync`
- `Shared/Cluster/PartitionMembership.cs`: `NextChangeTime`, `Emptied`; `Shared/Cluster/ClusterClock.cs`
- `Shared/Cluster/PartitionManager.cs`: the classification of an emptied layout as destroyed
  (`m_destroyed`); `Shared/Cluster/PartitionPersistence.cs`: `ReleaseDestroyed`, `ReleaseEmptied`,
  `UpdateDrain`
- The game: `MyCharacter.Die` sets `Save` to false and leaves the body in the world
- What refuses to close a frozen grid (`ClusterRuntime.IsFrozen`, published to other plugins as the
  AppDomain data `CometWorks.Cluster.IsFrozen`): `Shared/Cluster/GridDeleteService.cs`,
  `ShipStorageService.Storing` (the vanilla ship storage terminal), and in the Hangar plugin
  (CometWorks/hangar) `StoresInFlight.Take` and `StoresInFlight.End`

Where the documents and the code differ, the model follows the code (`main` at `75757008` with the SE-2332 fix):

| Document | Code |
| --- | --- |
| Persistence §5.2: the handover tee is accepted by its `transferId` while the handover record is live or committed, so a retry that races the commit is accepted | `RegisterSave` has one fence for every kind: the sender owns the partition at exactly the save's generation. It is checked before the repeat check, so a retried tee registration after the commit is refused even when the row exists. The Gateway commits only once the tee is catalogued (`tee-status`, `TeeCatalogued`), so nothing depends on the retry |
| §5.2: sequences strictly increase | The same, but a gap is accepted (SE-819: the registry may have lost rows in an unclean stop). A repeat of a catalogued row adds its location. The same id with other content is refused by name (`SaveContentConflictException`, SE-2345), and the node then continues past the catalogue's newest sequence (`Resync`) |
| §5.3 fact 2: a split retires the parent id and creates new child ids | T-0339: a split may keep the parent's id for one output, one generation on. A save of that id from before the split is then the parent's state and is read through the split |
| §5.3 fact 3: member churn between partitions is not in the lineage, dedup at load resolves it | T-0339 design C: a transfer is a lineage record (a split with two inputs and the same two ids as outputs), so churn is cut by member lists like a split |
| §5.3: `cover(X, until)` takes saves "with (gen, seq) older than `until`" and operations by `opTime` | `Newest` and `EnterCoverHop` compare generations only, never `ClusterTime` (SE-2332): `until` is a generation, an input `(P, g)` of an operation is read from saves of `P` up to `g`, and an operation stands at the generation it gives `X`. See [Findings](#findings) |
| §5.4 step 3: keep the copy from the highest `(gen, seq)` | `LoadRecovery` reads the cover files in that order across partitions and takes an entity once. Generations of different partitions are not comparable, so which copy wins is arbitrary when two files of a cover hold the same entity |
| §5.6 rule 3: uncollapsed lineage operations pin their inputs' newest saves | `PlanRetention` retains the cover of every partition directly, and one save of every retired partition (`keepRetired`) |
| §5.6 rule 4: an entry whose only locations are unreachable is not deleted | Retention does not run while no holder at all is usable. Otherwise an unretained row is marked `PendingDelete` whatever its holders, and stays until the holder acknowledges |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `owner[p]` | Ownership row: node and generation. Generation 0: the id is not in use. No node: released | Orchestration §3.3 | `PartitionOwnership` |
| `retired` | Partitions a lineage operation retired | Persistence §5.3 | `GatewayRegistry.IsRetired` |
| `lineage` | Lineage records in the order applied: kind, inputs and outputs as (partition, generation), member lists, cluster time. `src` names the source of a transfer | Persistence §5.1, Partitioning §3.5 | `LineageRecord` |
| `saves` | Catalogued saves: partition, generation, sequence, kind, cluster time, holders, and the members the file holds | Persistence §5.1 | `SaveRegistration` |
| `nparts` | Highest partition id in use | Partitioning §3.4 | `NextPartitionId` |
| `reqs` | Registrations nodes sent; never removed, so each can arrive late, twice or never | Persistence §5.2 | `POST /registry/saves` |
| `live[n][p]` | The copy node `n` simulates: generation, members, last save sequence | Partitioning §3.1 | `PartitionPersistence.State` |
| `up`, `fenced` | Node process runs; it runs although the registry declared it dead | Orchestration §4.1 | node process, `m_fenced` |
| `reach[n]` | The host of `n` exists, and with it the save files `n` holds | Orchestration §9.3 | `HolderUsable` |
| `clk[n]`, `topo[n]` | The node's cluster clock and the time of its last lineage operation | Partitioning §5 | `ClusterClock`, `m_topologyClusterTime` |
| `world[p]` | History: the members partition `p` should have, by the lineage and the last recovery | | |
| `gone` | History: the grids something other than the cluster destroyed (Hangar store, grinder, delete) | | |
| `cnt` | Budgets used | | |

A node owns a partition (`Owns`) when it is up, not fenced, holds a copy and the registry row names
it at the copy's generation.

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `Capture` | Write a save file of a partition with members (periodic or handover tee) under the next sequence and send its registration, stamped with the node's clock. The save keeps its number whatever the registry answers (SE-2345). A fenced node does it too: the zombie's late flush | `QueueCaptured`, `QueueHandoverTeeAsync`, `WriteLoop`, `SaveSequencePolicy.AfterSave` |
| `RegisterSave` (step `Register`) | Catalogue a registration if the sender owns the partition at exactly its generation, its id is not catalogued and its sequence is later than every catalogued one of the generation | `RegisterSave`, `RequireNewerSequence` |
| `Replicate` (step `ReplicaPush`) | Record a second holder of a partition's newest save | `ReplicaWork`, `RegisterHolder` |
| `Split` (step `SplitAny`) | One input, two outputs with member lists. Either the input is retired and both outputs are new ids, or the first output keeps the input's id | `ApplyTopology`, `ApplyLineage` |
| `Merge` | The absorbed partition is retired, the survivor moves one generation on | `ApplyLineage` |
| `Transfer` (step `TransferAny`) | Members move from one partition to another, both one generation on | `ApplyLineage`, `IsTransfer` |
| `HandoverCommit` (step `Handover`) | The handover reduced to what the catalog sees: the tee of the source's generation is catalogued, then the row moves to the target one generation on and the target runs the tee's content | `GatewayRegistry.Commit`, `TeeCatalogued` |
| `Recover` | An unowned partition with a cover goes to a serving node, which loads the cover | `ClaimRecoveries`, `LoadRecovery` |
| `Destroy` | A grid leaves the census without the cluster closing it: stored in the Hangar, ground down, deleted. Never while a handover holds its partition frozen. If it was the last member, the node sends an empty `Final` | `PartitionMembership.Evaluate` (`Emptied`), `PartitionManager` (`m_destroyed`), `ReleaseDestroyed`, `ReleaseEmptied`; the frozen guard: `GridDeleteService`, `ShipStorageService.Storing`, Hangar `StoresInFlight.Take` and `End` |
| `Die` | A body dies and leaves the census, but stays alive. If it was the last member, the node sends the empty `Final` only with `DeadBodyCounts` | `MyCharacter.Die`, the alive-member check in `PartitionManager` |
| `DrainRelease` | A closing node releases a memberless partition unowned once its last save is catalogued; that save stands | `UpdateDrain`, `ReleaseEmptyRecoveries` |
| `Retention` | Every save that is neither among the newest `KeepN` of its partition (one for a retired partition) nor in a cover is deleted | `PlanRetention`, `AcknowledgeDelete` |
| `Tick` | A node's clock moves on | `ClusterClock.Now` |
| `NodeCrash`, `NodeRestart` | The node process dies and loses its copies; its files stay | |
| `HostLoss` | The host is gone for good with its node and files | Orchestration §9.3 |
| `NodeDeclaredDead` | The registry releases every row of a node, one generation on. If the node still runs it is a zombie | `ExpireLeases`, `ReleaseOwnership` |
| `FencedExit` | The zombie notices and drops what it held | fenced exit of the node |
| `GatewayLosesSave` (step `GatewayRestart`) | An unclean Gateway stop forgets the newest save row of a partition; the file stays on the node | StateDurability.md |

The Registry indexes partition histories by output generation. `Before` models the exclusive upper
bound on each list of splits or merges. `MergeRange` excludes every generation through the anchor
and every generation at or beyond the input cut. Equal generations keep their lineage order.
The index is derived from the records, so adding a producer invalidates that partition's cached
index. Rebuilding the catalog discards the cache.

`Cover` is `ResolveCover` with `EnterCoverHop`: the newest reachable save of the partition before
the bound, dropped when it is from before a split that kept the id; without one, the inputs of the
split that produced the partition, cut to its member list; then the other inputs of every merge
after that point. `SavePos`, `LinPos` and `InputBound` say what "before" and "after" compare: the
save's generation, the output generation of the record, and the input's generation. The stamped cluster
times stay in the records (`RegisterSave` compares them), but no cut reads them.

The failure actions of the ticket map as follows. Owner crash between capture and registration:
`Capture`, `NodeCrash`, `NodeDeclaredDead`, then `RegisterSave` is refused. A zombie's late flush:
`NodeDeclaredDead` of a running node, `Capture`, refused. A retried registration racing a handover
commit: the tee's request stays in `reqs` after `HandoverCommit`, refused. Loss of a holder:
`HostLoss`. Gateway restart: `GatewayLosesSave`. Retention deleting saves: `Retention`.

## Simplifications and assumptions

- The node epoch is left out of the fence. Every way a row loses its owner moves the generation on,
  so a registration of an old incarnation always names an old generation.
- A lineage operation is one step. On the node the change is stamped in the membership pass and
  applied by a worker later; the layouts it touches are locked until the answer, so nothing is
  captured in between (T-0354).
- Recovery claim and load are one step, and the load reads every file of the cover. The node
  neither saves nor hands over the partition while the load runs (`RecoveryLoading`, SE-2311), so
  nothing can happen to the copy in between. The fallback
  list of a claim and the census screen that drops entities alive on another node (`LiveElsewhere`)
  are not modeled: the properties are about the cover the registry resolves.
- A sequence is given back only when no file was written (`AfterSave`), which is no step here. No
  step leaves a node's sequence behind the catalogue, so the refusal of a catalogued id with other
  content and the node's `Resync` never happen; S9 checks that ids stay unique without them.
- Retention deletes in one step. A row marked `PendingDelete` is already invisible to `Newest`.
- `GatewayLosesSave` is the only effect of a Gateway restart here. A Gateway swap (SE-2104) is a
  clean stop and loses nothing. Ownership rows and lineage
  records are taken as durable. What the registry does after losing those is Models 5.
- Copies of a zombie are not counted as owned. That a zombie stops is Models 2.
- Not modeled: startup claims of a node's own local saves (`ClaimPartition`, `LoadAssigned`), the
  hold of recovery claims on a node whose voxel replica is behind (SE-2326), the voxel fence of a
  handover (SE-2263), `Repair` imports, `AmendSave`, snapshots and pins, global saves, voxel bases and
  journals, the catalog rebuild from node disks (§5.7), the late-save report and its hold (T-0347),
  the lease holds (`NewerSaveHeld`), corrupt holders, the archive of retired partitions.
- The anomaly windows of Persistence §8.3 are outside the properties: the model has no global state,
  money or voxels, items inside an entity do not exist, and losing what was never saved, or whose
  every copy is unreachable, violates nothing.

## Properties

| | Property | Promise |
| --- | --- | --- |
| | `TypeOK` | The variables keep their shape |
| S1 | `FencedWrites` | §8.2 invariant 1, the catalog's half: every catalogued save was written by the owner of its generation |
| S2 | `RetiredStaysRetired` | Nobody owns a retired partition again |
| S3 | `NoEntityTwice` | §8.2 invariant 2: no entity is a member of two owned partitions, so a recovery never restores what lives elsewhere |
| S4 | `NoSavedLoss` | §8.2 invariants 3 and 4: an entity a partition should have and that a reachable catalogued save holds is in the partition's cover |
| S5 | `NewestSelected` | §8.2 invariant 4: a cover never takes a save while a newer reachable save of the same lineage node is catalogued |
| S6 | `OneSavePerLineageNode` | §8.2 invariant 4: a cover holds at most one save per lineage node (a partition id between two splits that produced it) |
| S7 | `RetentionKeepsCovers` | §5.6: retention never deletes the newest save of a partition and never changes what a recovery of any partition restores |
| S8 | `GenerationsGrow` | §8.2 invariant 4: a generation never goes back |
| S9 | `SaveIdNamesOneContent` | §5.2, SE-2345: no two save files, catalogued or on their way, share partition, generation and sequence with different content |
| S10 | `NoResurrection` | SE-2039: a grid that something other than the cluster destroyed never comes back. Checked only in runs without failures: a crash rolls back to the newest save by design |

No liveness property: the catalog has no loop of its own that must finish, a recovery that is never
claimed is the node lifecycle's.

## Constants

- `ClockSkew`, `ClockTies`: with both `FALSE` all nodes share one clock and every stamp moves it on,
  so stamps follow the order of events. `ClockSkew` gives every node its own clock, `ClockTies` lets
  two stamps be equal. Since SE-2332 no cut reads a stamp, so the configurations with skew or ties
  check that the cover does not depend on them. With `ClockTies` and `MaxTime = 1` every stamp is
  the same (`Ties*.cfg`).
- `KeepN` is 1 in every configuration (3 in the code), so that retention deletes in a short run.
- `Bodies`, `MaxDestroys`, `MaxDeaths`, `MaxDrains`: which entities are player bodies, and the
  budgets of `Destroy`, `Die` and `DrainRelease`. All zero or empty outside the `Resurrect*` runs,
  which leave out splits, merges and failures.
- `DeadBodyCounts`: `FALSE` is `main` before SE-2458 (an alive member keeps the partition from its
  empty `Final`), `TRUE` the fix (only an alive member that is still saved does).

## Runs

On sdx2 (Linux, 2 workers, 6 GB heap, shared with other runs), 2026-12-09, against `main` at `75757008`
with the SE-2332 fix. Every configuration has 2 nodes, 3 entities, partitions 1 = {a, b} and 2 = {c}, at
most 4 partition ids, node symmetry. "All" is S1 to S9. "Event order": one clock, every stamp moves it
on. "Ties": one clock that never moves (`ClockTies`, `MaxTime = 1`), every stamp is the same. "Skew": a
clock per node.

| Configuration | Clocks and failures | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Main.cfg` | Event order. 2 saves, 1 split, 1 merge, 1 handover, 1 node crash | All hold | 3,976,641, 1,672,437 | 282 s |
| `Ties.cfg` | Ties, same bounds | All hold | 1,025,918, 399,903 | 53 s |
| `ClockTie.cfg` | One clock with ties. 1 save, 1 merge | All hold | 180, 98 | 1 s |
| `SkewMerge.cfg` | Skew. 1 save, 1 merge, 1 node crash | All hold | 12,939, 4,923 | 1 s |
| `SkewSplit.cfg` | Skew. 1 save, 1 split, 1 node crash | All hold | 111,327, 36,169 | 5 s |
| `SkewTwice.cfg` (manual) | Skew. 2 saves, 1 split, 1 merge, 1 handover, 1 node crash | All hold | 10,963,643, 4,009,403 | 760 s |
| `MainTransfer.cfg` (manual) | Event order. 2 saves, 1 split, 1 merge, 1 transfer, 1 node crash | All hold | 4,885,945, 2,221,967 | 497 s |
| `MainHostLoss.cfg` (manual) | Event order. 2 saves, 1 split, 1 merge, 1 handover, 1 host loss, replication | All hold | 5,991,420, 2,815,247 | 332 s |
| `MainZombie.cfg` (manual) | Event order. 2 saves, 1 split, 1 merge, 1 handover, 1 zombie, 1 lost Gateway row | All hold | 11,020,130, 4,035,610 | 547 s |
| `TiesTransfer.cfg` (manual) | Ties, bounds of `MainTransfer.cfg` | All hold | 248,352, 98,645 | 15 s |
| `TiesHostLoss.cfg` (manual) | Ties, bounds of `MainHostLoss.cfg` | All hold | 765,788, 358,347 | 42 s |
| `TiesZombie.cfg` (manual) | Ties, bounds of `MainZombie.cfg` | All hold | 2,835,936, 962,465 | 125 s |

Before the fix (`main` at `75757008`, same host) `MainClockTie.cfg` and `MainSkewMerge.cfg` violated
`NoSavedLoss`, `MainSkewSplit.cfg` `NewestSelected` and `MainSkewTwice.cfg` `NoEntityTwice`; with the fix
those bounds are `ClockTie.cfg`, `SkewMerge.cfg`, `SkewSplit.cfg` and `SkewTwice.cfg`, now checked for
all properties.

The SE-2458 runs, on sirius (Linux, 3 workers, 2 GB heap), 2026-12-07, against `main` at `f7adc58`.
Partition 1 = {a, b} with `b` a body, 2 = {c}; 2 saves, 1 handover, 2 destroys, 2
drains, no splits, merges or failures. "All" is S1 to S10.

| Configuration | Variant | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Resurrect.cfg` | `main`: a dead body keeps the partition from its empty `Final`. 1 death, no destroy while frozen | `NoResurrection` violated in 5 states: `Destroy`, `Die`, `DrainRelease`, `Recover` | about 950, 500 | 1 s |
| `ResurrectFixed.cfg` | `DeadBodyCounts`, same bounds | All hold | 97,446, 26,533 (333,703, 92,723 on sdx2 on 2026-12-09: the clocks run since SE-2332) | 3 s |

The CI set (the runs marked `ci` in `runs.txt`) took about 6 minutes on the loaded sdx2. A run that ends at a violation stops
its workers at slightly different points, so its counts vary from run to run. With 3 saves instead of 2, `Main.cfg` did
not finish in 10 minutes (over 19 million distinct states), so a third save stays out.

## Findings

**[SE-2332](https://tasks.cometworks.se/tasks/SE-2332): the cover was cut by node cluster time. Fixed.**
The registry applies saves and lineage records in their real order, but `ResolveCover` ordered them
again by the `ClusterTime` each node stamped from its own clock. When a save carried a stamp at or
after that of a lineage operation applied after it:

- a merge was not seen as newer than the survivor's save, the absorbed partition was left out of the
  cover, and a crash before the survivor's next save lost its members although their save was
  catalogued and reachable (`NoSavedLoss`);
- the children of a split read an older save of the parent and skipped its newest (`NewestSelected`);
- a split stamped before an earlier merge made the merge input count again, uncut, so one entity was
  in the cover of two partitions (`NoEntityTwice`).

The stamps get out of order between two nodes (a tee stamped on the source, a merge or split on the
target right after the handover; `ClusterClock` slews up to 2 s of error away at 0.1 %), or on one
node within a millisecond. The fix cuts the walk by generations, as `Docs/Gateway/StateDurability.md`
rule 3 asks: `Newest` takes saves below a generation, an input `(P, g)` is read from saves of `P` up
to `g`, and a split or merge stands at the generation it gives the partition. `RecordLineage` refuses
a record that keeps an id at its input generation, which the walk could not order. The registry
self-test `cover-ignores-stamps` replays the three cases with stamps in event order, tied and
reversed. The configurations that found it run with the fix and pass (see [Runs](#runs)).

**[SE-2458](https://tasks.cometworks.se/tasks/SE-2458): a dead body keeps a stored grid's partition
alive.** `Resurrect.cfg`: a grid is stored in the Hangar while the player's body is the only other
member, and the player dies before the next save. A dead character is still an entity, but
`MyCharacter.Die` sets `Save` false, so it is out of the census. `PartitionManager` saw a member
alive outside the census and did not count the layout as destroyed, so no empty `Final` was sent
and the newest save, the one that still holds the grid, stayed the cover. The drain released the
memberless row and the next recovery loaded the grid back beside the Hangar copy. Seen on the live
cluster on 2026-12-07. The fix counts an alive member only while it is still saved;
`ResurrectFixed.cfg` checks it.

**[SE-2466](https://tasks.cometworks.se/tasks/SE-2466): a store during a handover freeze.**
The handover tee is captured, the Hangar stores a grid of the frozen partition, and the target loads
the tee, grid included (`NoResurrection` violated in 5 states: `Capture` (tee), `Destroy`,
`Register`, `Handover`). The Hangar did not read the cluster's frozen mark, and neither did the
vanilla ship storage terminal. Fixed: both refuse a store while any grid of the group is frozen, and
a Hangar store that lands on a grid frozen meanwhile without a handover call (a drain) takes its
entry back. `Destroy` now always has the not-frozen guard; the switch `FrozenStoreRefused` and
`FrozenStore.cfg`, which showed the path, are gone.

Seen while reading:

- `QueueHandoverTeeAsync` notes that a periodic save queued after the tee reserved its sequence
  "may land first". `RequireNewerSequence` would refuse the tee then. The periodic saver skips a
  partition with frozen members, and a capture freezes them, so no such save is queued: the comment
  is out of date, not the code.
- A recovery claim offers every older save of a cover file's partition as a fallback, read through
  the same filter. The model's recovery reads the cover only.
