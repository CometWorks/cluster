# Voxel journal

One storage has three cells, two regular nodes and one World Authority. Each cell represents a 64³ cube. The four operations cover partial overlap, containment and reset. Operation 5 is a second publication of operation 1 with a new id. The model checks the journal and replicas after the game captures a snapshot. It omits the local preview of a drill cut, delivery to clients, serialization and CPU budgets.

The protocol and regression cases come from [SE-2728](https://tasks.cometworks.se/tasks/SE-2728), sections 3 and 6 of the attached plan v2. Run `Models/check.sh VoxelJournal --all` on an SDX host.

## State and actions

Paths below are relative to `Shared/Cluster` except for the Registry.

| State and action | Code | Rule |
| --- | --- | --- |
| `outbox`, `Publish` | `VoxelJournalService.FlushDirty`, `SyncLoop` | A large range can publish before it settles. With `Dedup`, the unchanged settled read retires it. Messages remain available for retry. |
| `history`, `Seen`, `Accept` | `VoxelJournalService.Accept`, `Append`, `m_operations` | Assign each operation id one sequence. The model keeps even truncated ids and retains their values for the reference replay. An already accepted id has no effect. |
| `durable`, `stubs`, `Persist`, `Covered` | `WriteFile`, `Supersede`, `SupersedeCovered`, `VoxelJournalCoverage.CoveredBy`, `ReplaceWithStubs`, `VoxelCompactionPolicy.Superseded` | A later durable reset covers an older range. With `Coalesce`, a later absolute write can cover it too. Stubs retain the original sequence. Keeping the original payload also exercises coalescing a batch from a legacy journal. |
| `wa`, `ApplyWa`, `Apply`, `Replay` | `VoxelJournalService.Apply`, `m_applied` | Apply a contiguous prefix. A reset restores generated cells (zero), regardless of whether a legacy payload is present. |
| `UnloadWa`, `AppearWa` | `ReplayAppearedStorages`, `QueueAuthorityReplay`, `VoxelReplayPolicy.Retained`, `Apply`, `IsCompactable`, `CanSnapshot` | While the World Authority has no local map, its replay position is unavailable (−1). It can still receive edits. On appearance it installs the latest base and replays the tail before snapshotting. |
| `gen`, `RestartWa` | `ClusterRuntime.AuthorityGeneration`, `VoxelJournalService.Load`, `VoxelJournalCodec.Read`, `Hydrate` | Reading compressed and legacy ranges yields the same history. One restart can lose a suffix while the Registry retains the old row. The World Authority reinstalls the base. |
| `row`, `Report` | `VoxelCatalogReportPolicy.Ready`, `ClusterRegistry/GatewayRegistry.ReportVoxelJournal` | Wait for local replay. Only a new generation may rewind a row. |
| `base`, `cut`, `Compact`, `Truncate` | `VoxelJournalService.Compact`, `CompactionTick`, `CheckJournalSize`, `VoxelCompactionPolicy.CanSnapshot`, `TruncateJournal`, `VoxelCompactionPolicy.Cut` | Snapshot the applied tail. Size and clock triggers both select the same action. Startup replay and missing or replaying maps cannot supply a new base. Delete at most through the lowest active replica report. |
| `replica`, `reported`, `serving`, `Fetch`, `Ack` | `SyncLoop`, `PrepareBatch`, `VoxelJournalCoverage.CoveredOffsets`, `Apply`, `Coalescing`, `NoteDrained`, `CaughtUp`, `GatewayRegistry.ReportVoxelReplicas` | A node fetches up to four storages in parallel. Each fetch covers a contiguous batch. The node applies the batch before reporting. The Registry takes a pass as one atomic batch. If any row would regress it rejects the entire report, modeled by retaining the previous watermark when a sibling storage regresses. Only a starting replica coalesces a batch. Both nodes count as active, including one that has yet to report. |
| `regenerated`, `Restart` | `PrefetchBases`, `FetchBase`, `PrepareReplay`, `ReplayAppearedStorages`, `FetchStorage`, `VoxelReplayPolicy.ReplayFrom`, `MaterializeCataloguedAsteroids` | Prefetch only stages verified bytes and leaves the watermark unchanged. A replacement node installs the base. With `InstallBase` a regenerated asteroid does too. Its next fetch uses the installed tail even when other storages still have entries queued. Resetting the report represents a fresh epoch. |
| `fence`, `imported`, `Request`, `Import` | `VoxelJournalService.BeginRecoveryFence`, `RecoveryFence.Ready`, `GhostGrids.AwaitVoxelFence` | Once the bounded writes have arrived, a serving node samples a sequence. It waits for application or records a timeout before it builds a unit's saved grids. Until SE-2946 a partition import and recovery waited the same way (`WaitForFence`, `PartitionPersistence.LoadRecovery`). |

The crash case permits the Registry to see a volatile suffix to exercise the lost-tail rule. Nodes fetch only durable entries. This abstracts a cluster restart onto a consistent backup. It does not cover preserving a replica that already saw a lost suffix. `Promotion.tla` covers promoting a standby with a different journal. The fence covers the sampled prefix. An edit still on a crashed source cannot be inferred from that prefix.

## Checks

`Converges` and `RegeneratedConverges` compare caught-up copies against a replay of every accepted write. `StubSafe` checks the same replay starting at the latest base with all stubs skipped. `NoLostCut` compares the result with a history that omits duplicate publications. `CutSafe` checks the base and both replicas against the cut. `RowMonotonic` checks successive Registry rows. `ImportFenced` checks the recorded sequence at import, with an explicit timeout exception.

| Configuration | Bound | Expected result |
| --- | --- | --- |
| Main | 2 | Shared safety checks only |
| MainDuplicate | 3 | `NoLostCut` fails if a foreign write intervenes before the unchanged read publishes again ([SE-2329](https://tasks.cometworks.se/tasks/SE-2329)) |
| MainRegenerate | 2 | `RegeneratedConverges` fails when a pristine storage starts from the base tail ([SE-1954](https://tasks.cometworks.se/tasks/SE-1954)) |
| MainAppearWa | 2 | `Converges` fails if the World Authority keeps the skipped watermark on a newly generated map |
| Fixed | 2 | All checks pass with deduplication and base installation |
| FixedCoalesce | 2 | All checks pass with containment and batch coalescing |
| FixedCrash | 2 | All checks pass with containment and a possible restart |

## Local edit before capture

`DirtyCapture.tla` covers the gap before `Publish`. A replica has a local cut awaiting two matching reads in `FlushDirty`. An earlier remote write reaches `Apply` before the cut has settled. The baseline can then capture the incoming content under a new operation id, losing the cut. In the fixed case, `FlushDirty` captures the overlapping range immediately before the overwrite and retires it. The returning self edit then wins the overlap in journal order. If a second local cut arrived in the meantime, its echo must also restore that cut. `ShouldApplyRange` checks the recent write history, which includes these reapplications.

`DirtyCaptureBase` must violate `CutRetained`. With the capture alone, `DirtyCaptureEcho` must also violate it on a second cut. `DirtyCaptureFixed` checks both an unpublished cut and a forced snapshot already in the outbox. The matching game scenario is `P2-VOX-DEDUPE`.

`DirtyMerge.tla` covers the content of that capture. The range holds node-1's unpublished cut in one cell and pristine rock in another, where the incoming write from node-2 makes its own cut. The capture is published after that write, so whatever it holds in both cells is what every replica keeps. `MergeCut` is `VoxelJournalCoverage.KeepBothCuts` in `FlushDirty`: in the overlap the lower content wins. `DirtyMergeBase` captures the local content alone and must violate `ForeignRetained`: node-2's cut is undone wherever node-1's range covers it. `DirtyMergeFixed` keeps both cuts. A foreign fill inside the unpublished range is lost, which the model does not show.

## Promotion of the other World Authority slot

`Promotion.tla` covers a managed deployment with two World Authority slots ([SE-3067](https://tasks.cometworks.se/tasks/SE-3067), [SE-2403](https://tasks.cometworks.se/tasks/SE-2403)). Each slot has its own journal and mod Storage on disk. A swap, a crash or a cold start can give the role to either one. The Registry records the data slot, the one whose disk holds the current data.

| State and action | Code | Rule |
| --- | --- | --- |
| `data` | `GatewayRegistry.WorldAuthority.DataNode`, `DataRoot`, `DataHost` | The first slot that registers becomes the data slot. After that only `Serve` moves it. |
| `Register` | `GatewayRegistry.RegisterNode`, `WorldAuthorityDataSource` | A slot other than the data slot is told where the data is. |
| `Copy` | `ClusterRuntime.TakeOverData`, `WorldAuthorityData.Copy` | The copy replaces the slot's old journal as a whole, through a staging folder and a rename. |
| `Serve` | `POST /registry/world-authority/data`, `ConfirmWorldAuthorityData` | The Registry stores the new data slot before the journal and the world load. |
| `closed`, `Seal` | `VoxelJournalService.Seal`, `WorldAuthorityPersistence.WriteLoop` | In a swap the old World Authority refuses new entries before it reports Empty. Its process still answers after that. |

`AckedServed` checks that a serving World Authority has every entry one acknowledged. `AckedKept` checks that the data slot's disk has them.

| Configuration | Expected result |
| --- | --- |
| Promotion | Both checks pass |
| PromotionBefore | `AckedServed` fails: the promoted slot loads its own old journal |
| PromotionUnsealed | `AckedServed` fails: the closed World Authority acknowledges an entry after the copy |
| PromotionEarlyConfirm | `AckedKept` fails: the slot crashes before its copy is complete, and the next one copies from it |

The copy reads the other slot's folder on the same host. The model does not cover a source folder that is gone. In that case the promoted World Authority logs an error and serves with its own data.

### MES asteroid lifecycle

`Encounter.tla` follows one unique spawn on two nodes. Disk and replica states are
absent (0), active (1) and retired (2). Build and rock states are absent (0),
pristine (1) and edited (2). Mining abstracts the existing journal replay model
as one step once the node learns of the edit.

| Action | Code |
| --- | --- |
| Commit, Cleanup | EncounterAsteroids writes the authority manifest before publication. MES cleanup and UnvisitedNpcSweeper retire the rock by grid ID or the stored voxel ID. A removal supersedes retries of the same spawn. |
| Receive, Restart | GlobalStateChannel snapshots restore the active set on a fresh node. |
| Start, Finish, Drop | EncounterAsteroids.Update polls a worker, checks membership and the current base again, and closes retired maps. |
| Bind | GridsSpawned binds the main grid ID to a live record. The grid moves from absent (0) through spawned (1) to bound (2). A delayed binding cannot recreate a retired record. |
| Spawn | On the next update, the Octahedron MES hook resumes SpawnPrefab with the installed voxel ID. |
| Mine | VoxelJournalService replays edits and installs compacted bases. |
