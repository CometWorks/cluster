# Partition terrain ownership

[SE-2737](https://tasks.cometworks.se/tasks/SE-2737) asks whether another crew can find a tunnel
after the ship that dug it leaves. Two models check separate parts of that design. Run both with
`Models/check.sh TerrainOwnership --all`. [VoxelJournal](../VoxelJournal/README.md) covers the
shipping World Authority journal.

## Ownership and visibility

`TerrainOwnership.tla` follows two cells through four generations. P on node 1 can cut both at
once. A split leaves P and Q (node 2) one cell each. P leaves its cell in offline row T. A regular
node can reset T's cell without waking a grid. Q can then take both cells on merge. Each generation
can end before any writer finishes. Group numbers identify immutable revisions, including the reset.
A higher number means a later edit on that cell. The two independent cuts after the split can arrive
in either order.

The table maps the attached plan to the experimental `Test/partition_terrain.py` and names the
limits of that comparison. The prototype serializes one contact area. The split into independent
writers, the game simulation and the Registry transaction are design checks.

| State and action | Plan section | Prototype and assumptions |
| --- | --- | --- |
| `epoch`, `Transfer`, `grants` | Handover, split and merge | A generation change revokes old permissions and transfers the published manifest. A pending group can abort. The transfer uses the same generation check as a cut in `Holder.commit`. Atomic revocation across multiple owners is an assumption. |
| `view`, `Install`, `Thaw` | Offline and online | `Pair.install` verifies the bytes before use. A node may fetch from a single holder once it knows the agreed manifest. It can write only after installing every revision it owns. The model assumes an installed cell is ready for physics. |
| `sent`, `Send`, `Store`, `copies` | Drilling, shared ground | A writer submits one group per generation. Each holder can receive a delayed copy. `Holder.commit` checks the previous head and generation. A copy here represents the whole immutable group, including content and material. |
| `current`, `Publish`, `committedEver` | Drilling, resets | `Pair.publish` requires both holders. Publication installs all references together. Reset 4 points back to the source with a new revision. The history set is a test oracle. Occupancy and timing are outside the model. |
| `pin`, `Backup`, `Collect` | World saves | A pin names a committed manifest. Collection must keep both copies of its dependencies along with current and pending blocks. The model holds one pin through the end. `Pair.change` records pins as manifests. The SQLite prototype retains every revision and runs no collection. Integrating this rule with `GatewayRegistry.RetainBackupHolds` and `PlanRetention` remains a separate step. |
| `up`, `crashes`, `Crash`, `Recover` | Shared ground | A node and its local holder can go down once. The node loses its grants and in-memory view. The holder keeps its disk. The node has to install any missing revisions before thawing. |

## Publication on two holders

`Pair.tla` opens up the publication step for one serialized writer. It allows a crash between either
holder update and the reply, including a second crash during recovery. The holder can receive a
delayed message after the next operation. A retry of an installed hash succeeds without changing
the manifest. A verified block can repair a damaged copy. The model assumes intact storage. These two models have separate state spaces. They do not prove that the implementation
composes them correctly.

| State and action | Plan section | Prototype and assumptions |
| --- | --- | --- |
| `sent`, `Begin` | Drilling | The caller of `Pair.publish` can resubmit the exact request. Four distinct hashes stand for a cut, transfer, reset and pin. The next request waits for the previous acknowledgement. |
| `disk`, `Commit` | Shared ground | `Holder.commit` advances from the expected parent to the requested head. Each hash identifies one complete manifest and generation. A conflicting request cannot replace a different head. |
| `ConflictingRetry`, `Preflight` | Shared ground | `Pair.publish` reads each head before updating either. Both must match the request or its parent. The caller serializes publications, including retries. Concurrent coordinators would need a separate fence. |
| `ack`, `Confirm`, `visible`, `Recover` | Shared ground | `Pair.publish` acknowledges both copies. `Pair.recover` reads matching heads or pauses. A read may return the agreed new head before a lost reply reaches the caller. |
| `up`, `crashes`, `Crash`, `Restart` | Shared ground | Any coordinator or holder restart clears the last observed head. Disks and the caller's request survive. A permanent disk loss or a caller that loses the only copy of a pending request needs separate reconciliation. |

## Checks

Both modules check `TypeOK`. The table lists each deliberately broken configuration. These are
counterexamples to removing a rule in the proposed design. They make no claim about defects in
the shipping journal.

| ID | Property | What breaks without the guard |
| --- | --- | --- |
| S1 | `OneWriter` | `Dual` leaves P writing the cell that Q takes. |
| S2 | `CompleteGroup`, `NoLostCut` | `Partial` publishes just one cell of a two-cell cut. Every committed cell must retain its revision or a later one. |
| S3 | `FreshCommit`, `NoResurrection` | `Unfenced` lets an old publication replace a reset even though both holders checked the generation when they stored it. |
| S4 | `FreshStore` | `StaleHolder` accepts a late write after a transfer. |
| S5 | `Recoverable` | `Unpinned` lets collection remove a block needed to restore the backup. |
| S6 | `SafeThaw` | `EarlyThaw` resumes a new owner against pristine terrain. |
| S7 | `NeverRewind` | `PairStale` lets an old packet roll back a holder. |
| S8 | `Durable` | `PairPartial` acknowledges a group with one copy. |
| S9 | `ConsistentRead` | `PairSplit` returns a head during disagreement. |
| S10 | `NoFork` | `PairFork` starts a conflicting retry on the lagging holder. Both holders accept different children of the same parent. The local test `test_conflicting_retry_cannot_fork_lagging_holder` reproduces this order. |
| L1 | `Progress` | Under weak fairness the nodes recover, regain their grants, drain current requests and agree on the latest view. |
| L2 | `Completes` | With eventual delivery and retries, the pair acknowledges every submitted operation and recovers its final head. |

Weak fairness applies to retries, restart, installation and thaw. The operator need never request a
transfer, backup or edit. Failures are bounded. Neither progress check imposes a time limit.
