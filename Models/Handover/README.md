# Handover model

`Handover.tla` models the handover of one partition between two regular nodes: the Registry's
ownership row and handover record, the Gateway's handover flow with its abort path, the
reconciliation pass that settles what the flow left behind, and the transfer records the source and
the target keep. It is the clientless fenced handover; client switching is left out.

The model reproduced [SE-2235](https://tasks.cometworks.se/tasks/SE-2235) and found two more
defects, listed under [Findings](#findings). It describes `main` at `4d84a7d` (2026-12-06) with the
SE-2235 fix, which has no switch any more;
[What changed since the model was written](#what-changed-since-the-model-was-written) lists what
the updates looked at.

## Sources

- `clustering-plan/Plan/Partitioning.md` §6.2 (state machine), §6.4, §6.5, §6.7 (failure matrix)
- `clustering-plan/Plan/Orchestration.md` §3.3 (ownership states), §9.7 (mid-handover failures)
- `Docs/Gateway/HandoverTransaction.md`, `Docs/Gateway/StateDurability.md`
- `ClusterRegistry/GatewayRegistry.cs`: `Begin`, `IssueGrant`, `ValidateGrant`, `Activate`, `Commit`,
  `Abort`, `FinalizeReconciliation`, `AbandonReconciliation`, `ExpireLeases`
- `ClusterRegistry/DirectGateway.cs`: `FencedClientlessHandover`, `ReconcileHandover`,
  `DecideReconciliation`
- `Shared/Cluster/ClusterControlServer.cs`: `Capture`, `PrepareImport`, `Import`, `Commit`, `Discard`,
  `ThawSource`, `ReleaseBegin`, `Status`
- `Shared/Cluster/VoxelJournalService.Fence.cs`: `CaptureFence`, `ExpectFence`, `WaitForFence`
- `GatewayRegistry.FenceTarget` and the target's discard tombstone (`ClusterControlServer.Tombstone`):
  the SE-2235 fix, ported to `main` from [cluster PR 263](https://github.com/CometWorks/cluster/pull/263)
  without its held-source cap
- `DirectGateway.SourceCleanup` and the release in `ReconcileHandover`'s Recover branch: the fix of
  SE-2327 and SE-2362, ported to `main` from [cluster PR 308](https://github.com/CometWorks/cluster/pull/308)
- Changes that are not on `main`, each behind a switch: the merged calls of SE-2221 on the
  multi-region stack (`se-2189-multi-region-integration`)

Where the documents and the code differ, the model follows the code (`main` at `4d84a7d`):

| Document | Code |
| --- | --- |
| Partitioning §6.2: six steps, the Registry sends Prepare, then Freeze, the source streams the snapshot to the target, the target reports Activated | The Gateway drives every step with a request to one node: capture (freeze and snapshot) on the source first, then prepare-import and import on the target, `Activate` and `Commit` in the Registry, commit on the target, release on the source |
| Orchestration §3.3: the row is `HandoverPending(src, dst, gen+1)` during a handover | The row stays `Owned(src, gen)` until `Commit`; a separate `HandoverRecord` (Begun, Active, Committed, Aborted, and the Reconciled flag) carries the transaction |
| Orchestration §9.7: source and target thaw or discard by themselves after `handoverResolveTimeout` (30 s) without a decision | No such timer on the nodes. A frozen source and a staged import wait for a request from the Gateway |
| Partitioning §6.2: "registry WAL write is the commit point" | `Commit` is written with the coalesced flush (`GatewayRegistry.PersistInterval`, 60 s), like every Registry change. A killed Gateway can come back without it. The code calls that an accepted trade; what follows such a stop belongs to the cluster phases model (Models 5) |
| Partitioning §6.2: step deadlines 2 s, 10 s, 5 s | Per-call timeouts of the Gateway's HTTP client; the import's deadline grows with the sector size |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `reg.owner` | The partition's ownership row: node, node epoch, generation. `"no node"` after a release | Orchestration §3.3 | `PartitionOwnership` |
| `reg.node[n]` | Node row: epoch, Active or Dead, lease live | Orchestration §4.1 | `NodeRegistration` |
| `reg.rec[t]` | Handover record of transfer `t`; `claimed` and `fenced` are the SE-2235 fence | HandoverTransaction.md | `HandoverRecord` (`TargetClaimed`, `TargetFenced`) |
| `grants` | One-time transfer grants, lost when the Gateway restarts | Partitioning §8.2 | `GatewayRegistry._grants` |
| `gw` | The handover flow the Gateway is running: phase and transfer | Partitioning §6.2 | locals of `FencedClientlessHandover` (`begun`, `captured`, `prepared`, `committed`) |
| `rc` | The reconciliation of one record: decided action and the calls still to make | Orchestration §9.7 | `ReconcileHandover` |
| `alive[n]`, `epoch[n]` | Node process and its incarnation | Orchestration §4.1 | node process |
| `live[n]` | Generation at which the node holds the partition as its owner, 0 if not | Partitioning §3.1 | `PartitionPersistence` owned generation |
| `srcT[n][t]` | Source record: none, captured (frozen), released, thawed; tombstone with `CaptureFence` | Partitioning §6.4 | `m_sourceTransfers`, `Transfer.Released`, `Thawed` |
| `tgtT[n][t]` | Target record: none, prepared, imported (staged, frozen), committed (live), discarded (also the tombstone a discard of an unknown transfer leaves) | Partitioning §6.5 | `m_targetTransfers`, `Transfer.Prepared`, `Imported`, `CommittedGeneration`, `Discarded` |
| `msgs`, `resps` | Requests to nodes keyed by `(type, transfer, node, epoch, generation)` and the newest answer to each kind | Partitioning §6.2 | `/cluster/capture`, `prepare-import`, `import`, `commit`, `discard`, `thaw`, `release` |

A node simulates the partition when it is up, `live[n] > 0` and it has no captured source record.
The messages carry the transfer id and the generation; the partition id is left out because there is
one partition.

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `GwBegin` | Record the handover as Begun, ask the source to capture. Which partition moves where and when (balancing, co-location, the shed of a saturated node, no move of the lobby partition or of a partition whose offline row stands) is left open: any owned partition may move to any Active node | `GatewayRegistry.Begin`, `FencedCapture` |
| `GwCaptured`, `GwPrepared` | Issue a grant, send prepare-import, then import | `IssueGrant`, `PostGranted`, `ImportWithFallback` |
| `GwImported`, `GwCommit` | `Activate`, then `Commit`: the row moves to the target at generation + 1 | `GatewayRegistry.Activate`, `Commit` |
| `GwTargetCommitted`, `GwReleased` | Target commit answered, source release answered, record finalized | `PostCommittedWithRetry`, `FinalizeReconciliation` |
| `GwGiveUpCommitted` | A failure after the commit cleans up nothing | the `catch` of `FencedClientlessHandover` with `committed` |
| `GwFail`, `GwDiscardAcked`, `GwDiscardFailed`, `GwThawAcked`, `GwThawFailed` | Abort path before the commit: discard on the target, then the source's cleanup, `Abort` when both were answered. The source is thawed while the row is still its own at the handover's generation, and released once the Registry moved past its copy (`SourceCleanup`, SE-2362); a release of a transfer the source does not know is answered 404, which the cleanup takes as done. When the discard failed, the Registry fences the target if it has not presented its grant; otherwise the source stays frozen ("source-held") for reconciliation | the `catch` of `FencedClientlessHandover`, `GatewayRegistry.Abort`, `GatewayRegistry.FenceTarget`, `DirectGateway.SourceCleanup`, `PostCleanup` |
| `OnCapture` ... `OnRelease` | A node handles a request in flight. The capture also refuses, with nothing frozen, while a recovery load or a Registry request of the partition is pending; the import answers only after the voxel fence wait (up to `voxel.fenceSeconds`, 5 s), which fails open | `ClusterControlServer` handlers, `GatewayRegistry.ValidateGrant`, `VoxelJournalService.WaitForFence` |
| `Reconcile`, `RcLossy` | Probe both nodes and decide Wait, Abort, Complete or Recover | `ReconcileHandover`, `DecideReconciliation` |
| `RcSend`, `RcAck`, `RcDone` | Make the decided calls in order, then `Abort`, `FinalizeReconciliation` or `AbandonReconciliation` | `ReconcileHandover` |
| `RcFailHard`, `RcFailSpurious` | The pass ends on a refused call, a stopped node or a timeout; the next pass starts over | the `catch` in `ReconcileHandovers` |
| `NodeCrash`, `NodeRestart` | A node process stops and loses its transfer records; it comes back with a new epoch | Orchestration §9.1 |
| `LeaseLapse`, `Expire` | The Registry sees the lease of a stopped node lapse, then marks it Dead and releases its row at generation + 1 | `ExpireLeases` |
| `Recover` | A live node claims the released row and loads the partition | `ClaimPartition`, Orchestration §9.1 |
| `FencedPurge` | A node that is not the Registry's owner at its generation closes its copy | the fenced-orphan purge in `PartitionPersistence` |
| `GatewayCrash` | The Gateway restarts: grants and the running flow are gone, the Registry keeps its state. A Gateway swap is the same step: it checkpoints the Registry and does not wait for a running handover | Orchestration §9.5, `GatewaySwap.cs` (`RunGatewaySwap`) |

One Gateway activity runs at a time (`gw` and `rc` exclude each other), as the `_rotation` semaphore
does for handovers and the automatic pass.

## Simplifications and assumptions

- One partition. Handovers of different partitions share no state in this protocol, and `Begin`
  refuses a second handover of the same one.
- Registry writes are durable when made. The code flushes them every 60 s (see Sources); a Gateway
  killed inside that window is Models 5.
- A node whose lease lapses has stopped. A node that runs on without a lease (a zombie) is Models 2.
  `FencedPurge` is the only place where a running node learns that it lost the partition.
- A request reaches only the incarnation it was sent to. `ValidateGrant` on `main` would accept a
  handover grant from a restarted target (it checks the node id, not the record's target epoch), but
  the node would have to restart and register within one request's timeout.
- Recovery is one step, without the save catalog (Models 3).
- The reconciliation probe reads the node's record in the step that decides. The calls that follow
  are ordinary requests, so they can be late.
- Handlers run in any order. A node's control server handles one request at a time in arrival order,
  so on one node a later request never overtakes an earlier one that has arrived; the model allows
  that too, which covers a request that is still on the network.
- An answer is the newest one of its kind. A new call forgets the previous answer, so a caller never
  acts on an answer from before its own call.
- Not modeled: clients and the route switch, presync and delta capture, `HandoverBlocked` (it only
  schedules), the sweep of finished transfer records (and with it the tombstones), the held-source
  cap of PR 263 on the multi-region stack (a target that stays up and unreachable forever), a Closed
  (draining) source.

## Switches

| Constant | `FALSE` | `TRUE` |
| --- | --- | --- |
| `MergedCalls` | `main` | SE-2221 on the multi-region stack: the prepare rides in the import call (one grant, the target prepares and imports in one step), and the source's release goes out together with the target's commit |
| `CaptureFence` | `main` | Proposed fix of F2: a thaw of an unknown transfer leaves a tombstone on the source that refuses a later capture, and reconciliation sends that thaw when the source does not know the transfer |

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `OneSimulating` | At most one node simulates the partition |
| S2 | `CommitNeedsRegistry` | A target's copy goes live only for a transfer the Registry committed |
| S3 | `NoThawAndCommit` | No transfer is both thawed and committed: the source never thaws after the commit, and a copy captured before the source ran on is never promoted |
| S4 | `RegistryKnowsLive` | A node that simulates the partition is the Registry's owner at that generation, so a stale generation is never live |
| S5 | `NoCopyAfterThaw` | No target holds an imported copy of a transfer whose source thawed (SE-2235) |
| S6 | `GenerationGrows` | The partition's generation never decreases |
| L1 | `Settles` | A handover that began ends aborted, or committed and finalized |
| L2 | `Unfreezes` | A frozen source copy is thawed or released, or its node stops |
| L3 | `StagedResolves` | A prepared or imported target copy is committed or discarded, or its node stops |

Liveness is checked under `FairSpec`: the Gateway's flow and passes, the request handlers, lease
expiry and the purge keep running. Crashes, restarts, timeouts and recovery carry no fairness, and
each kind of failure is bounded by its constant.

## Runs

2026-12-06, sirius (Linux), TLC 2.19 (tla2tools v1.7.4), 8 workers, 8 GB heap. Constants are nodes,
`MaxTransfers`, `MaxNodeCrashes`, `MaxGatewayCrashes`, `MaxSpuriousFails`. The rows not marked CI are
the manual runs. The SE-2235 and SE-2362 fixes have no switch since 2026-12-09; the rows of their
`Main...` configurations are gone and the other rows are from before that change. "All fixes" has
`CaptureFence` on, and
`MergedCalls` is off unless named; the `Main...` runs that expect a violation have only the named
fix off.

| Configuration | Constants | Switches | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `Fixed.cfg` (CI) | 2, 1, 2, 1, 1 | all fixes | S1 to S6 | pass | 3,342,585, 731,373 | 4 s |
| `FixedLive.cfg` (CI) | 2, 1, 1, 1, 1 | all fixes | L1 to L3 | pass | 831,532, 161,926 | 20 s |
| `Main.cfg` (CI) | 2, 1, 2, 1, 1 | all off (`main`) | S2, S6 | pass | 4,666,267, 968,041 | 5 s |
| `MainLateCapture.cfg` (CI) | 2, 1, 1, 1, 1 | `CaptureFence` off | L2 | violated | 319,477, 80,832 | 4 s |
| `FixedMerged.cfg` (CI) | 2, 1, 2, 1, 1 | all fixes, `MergedCalls` | S1 to S6 | pass | 1,883,665, 431,513 | 2 s |
| `FixedMergedLive.cfg` (CI) | 2, 1, 1, 1, 1 | all fixes, `MergedCalls` | L1 to L3 | pass | 461,844, 97,338 | 11 s |
| `FixedThreeNodes.cfg` | 3, 1, 2, 1, 1 | all fixes | S1 to S6 | pass | 8,880,340, 1,704,807 | 11 s |
| `FixedTwoTransfers.cfg` | 2, 2, 1, 1, 1 | all fixes | S1 to S6 | pass | 126,556,248, 16,285,603 | 151 s |
| `FixedLiveLarge.cfg` | 2, 1, 2, 1, 2 | all fixes | L1 to L3 | pass | 10,927,248, 2,323,014 | 255 s |
| `FixedLiveTwoTransfers.cfg` | 2, 2, 1, 0, 0 | all fixes | L1 to L3 | pass | 19,102,206, 2,656,104 | 1,529 s on msi |

The safety runs use node symmetry. The state counts of the runs that end in a violation vary a
little between runs, and so does the order of independent steps in their traces.

With `CaptureFence` off the model violates only L2. On `main` S2 and S6 hold within these bounds.

## What changed since the model was written

The model was written against `main` at `12466a7` and checked again against `4d84a7d` on 2026-12-06.
The handover transaction did not change: `Begin`, `IssueGrant`, `ValidateGrant`, `Activate`, `Commit`,
`Abort`, the two reconciliation ends, `FencedClientlessHandover`, `ReconcileHandover` and
`DecideReconciliation` are as they were, and so are the node's `Discard`, `Commit`, `ThawSource` and
release. PR 263 and PR 308 are still open, so their switches stay.

| Change on `main` | Effect on the model |
| --- | --- |
| SE-2263 (PR 284): the source adds a voxel fence to the capture, the target waits for it after the import, up to 5 s, before it answers | None on the state: the copy is imported before the wait and the wait fails open. The import's answer comes later, which the model already allows. Actions table updated |
| SE-2311 (PR 298): no handover while the partition's offline row stands; a capture during a recovery load is refused with 409 | A scheduling guard and a refusal with nothing frozen; both are behaviors `GwBegin` and `GwFail` already have |
| SE-2388 (PR 313), lobby partition (PR 289): which unit the balancer moves | Scheduling only |
| SE-2326 (PR 302): no recovery claim before the node's voxel replica caught up | A guard on `Recover`, which the model leaves open |
| SE-2407 (PR 327): the duplicate audit does not count the source of a committed, unreconciled handover for 300 s | The audit relies on that source being frozen. That is S4 and S1; on `main` they fail (F1), see there |
| SE-2330 (PR 303): a request whose body stops arriving for 15 s is closed | A stalled import or prepare body is now dropped by the node. A request that is only late is still handled |
| SE-2104 (PR 324): Gateway swap | A planned `GatewayCrash`; it does not wait for a running handover. Actions table updated |
| SE-2345 (PR 293), SE-2155 (PR 325) and the rest | Outside this model: save sequence numbers (Models 3), the standby World Authority, GPS, heap watch |

Added with this update: the `MergedCalls` switch. The trace validation of
[SE-2325](https://tasks.cometworks.se/tasks/SE-2325) rejected 17 rig handovers of multi-region builds
in which a late import call prepared and imported in one step. `main` sends two calls; the multi-region
stack sends one (SE-2221). With `MergedCalls` and `LateImportFence` off, the late import of SE-2235
takes 8 steps instead of 10 (`MainMergedLateImport.cfg`): no prepare has to reach the target first. `RecoverReleases` now follows PR 308.

### 2026-12-09: the SE-2235 fence is on `main`

The fix of PR 263 (on the multi-region stack) was ported to `main` without its held-source cap, and
the `LateImportFence` switch is gone with `MainLateImport.cfg`, `MainStalePromotion.cfg` and
`MainMergedLateImport.cfg`: the code is the switch's `TRUE` side. Before the change those three
configurations still found their violations on `main` (TLC on sdx1).

### 2026-12-09: SE-2327 and SE-2362 are fixed on `main`

The release of PR 308 was ported to `main`, and the `RecoverReleases` switch is gone with
`MainRecoverThaw.cfg`. The model now has what the code does in the flow's cleanup too, which the
switch left out: `GwFail`, `GwDiscardAcked` and `GwDiscardFailed` send the source a release instead
of a thaw once the row is no longer its own (`SourceCleanup`), the flow remembers which call it sent
(`gw.call`), and a release of a transfer the source does not know is answered as done. The trace
validator knows the Gateway's new `source-released-stale` line.

## Findings

### SE-2235 reproduced: a late import lands after the source thawed (S5, S3)

Fixed on `main`; the configurations below were removed with the fix.

`MainLateImport.cfg`, 10 steps: begin, capture, prepare, the import request is sent, the Gateway
times out (`GwFail`), its discard gets no answer (`GwDiscardFailed`), `main` thaws the source anyway,
and the import request still in flight is handled: its grant validates because `ValidateGrant` does
not look at the handover's state. The source runs again and the target holds an imported copy. This
is the trace of [SE-2235](https://tasks.cometworks.se/tasks/SE-2235).

`MainStalePromotion.cfg` continues it: the Gateway does not record the abort because a cleanup call
failed, so the record stays Begun. If the source then stops and its lease lapses, reconciliation
finds no viable source and a ready target, and completes the handover. The copy that goes live was
captured before the source thawed and ran on, so everything the source did since is lost, including
what it saved. With the fence both properties hold.

There is no trace with two nodes simulating from SE-2235 alone: the late copy stays frozen until a
commit, and reconciliation commits only when the source is gone.

### F1. Reconciliation thaws the source of a committed handover (S1, S3, S4)

Ticket: [SE-2327](https://tasks.cometworks.se/tasks/SE-2327)

`MainRecoverThaw.cfg`, 16 steps: the Registry commits the handover (the row is the target's at
generation + 1), the Gateway does not get the target's commit answered and gives up, the target
stops. Reconciliation decides Recover for the committed record, and Recover thaws a frozen source
whatever the record's state. The source now simulates the partition at a generation the Registry has
moved past, while the row is released and another node recovers the partition from the newest save:
two live copies until the source's fenced-orphan purge closes one. Partitioning §6.2 rules this out
("the frozen copies never thaw").

Code: `ReconcileHandover`, the last branch (`source.Status is { Released: false, Thawed: false }`
leads to `thaw` for a committed record too). Reproduced by the self-test `stale-source-release` and
fixed on `main` by the port of PR 308 (2026-12-09); `MainRecoverThaw.cfg` was removed with the fix.

Since SE-2407 the Registry's duplicate audit skips the source of a committed handover that is not
reconciled yet, for up to 300 s, because such a source is expected to hold a frozen copy. If the pass
that sent this thaw fails before `AbandonReconciliation` (the thaw's answer is lost), the record stays
committed and unreconciled while the source runs, and the audit says nothing about the second copy
until a later pass ends the record: one pass normally, longer while the source does not answer.

### F2. A capture that arrives after the abort freezes the source for good (L2)

Ticket: [SE-2328](https://tasks.cometworks.se/tasks/SE-2328)

`MainLateCapture.cfg`: the Gateway asks the source to capture and gives up on the call (a timeout,
or the Gateway restarts). The source does not know the transfer yet, so the thaw finds nothing, or
reconciliation sees a live owner without a record and aborts without a thaw. The record is Aborted.
Then the capture request arrives and the source freezes the partition for a transfer nobody will
settle: there is no record left to reconcile and no timer on the node. `Capture` checks the local
generation, not the handover's state. The request has to overtake nothing on the node; it only has
to be late, as the import body of SE-2235 was (34 s over a cut region link).

Checked by reading; not replayed on a rig. What a later handover of the same partition does with the
frozen members is not known. The node's control server handles requests one at a time in arrival
order, so a capture that already reached the node is handled before a later thaw or probe: the
capture has to be late on the network, a cut or slow link. A Gateway swap during the capture call
takes the Gateway-restart path of the trace.

### Not filed

- `ValidateGrant` accepts a handover grant from a new incarnation of the target (see
  Simplifications). Comparing the receiver's epoch with the record's `TargetEpoch` would close it.
