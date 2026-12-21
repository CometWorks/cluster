# UnitSaves model

`UnitSaves.tla` models the durability of one unit's auto-save
([SE-2942](https://tasks.cometworks.se/tasks/SE-2942)). The owner node saves the unit when it
changed. The Registry keeps the newest save in memory, commits it to `registry.db` and answers the
node. A Registry crash falls back to the last commit. A node loss, or a region link loss whose
window runs out, gives the unit to a main-host node that resumes from the Registry's save. A clean
stop writes a final save of the unit before it completes. A version number stands for the unit's
state; every `Tick` of the simulation makes a newer one.

Partition saves are covered by `SaveCatalog`. Units do not use that catalogue: their saves are
rows of the Registry (see `Docs/Gateway/StateDurability.md`, "Unit saves"), so this is a separate,
smaller model. The copies every host keeps are left out: a node loads from one only when it is the
Registry's current save, so they change no outcome the model checks, and the loss of the Registry
host's disk is covered by no model here. A unit here is one fixed thing: merges and splits
(SE-2939, `Models/GhostFlip/UnitLifecycle.tla`) and the loose entities a unit adopts are left out
too. The final pass waits for a regroup on its way and saves the adopted entities with the unit;
the rig `Test/unit_final_scenario.py` (P2-UNIT-FINAL) checks both, and the self-test section
`unit-save-import-regroup` checks that the import of host copies follows a merge and a split
after the backup. The unit index the hosts keep for a rebuild of a lost Registry is outside the model
as well: `unit-index-rebuild` and the rig `Test/unit_rebuild_scenario.py` (P2-UNIT-REBUILD) cover it.

## Properties

| Property | Meaning |
| --- | --- |
| `NoAckedLoss` | Every version the owner was told is saved is still in the Registry, after any crash. Otherwise the owner believes a save the Registry lost, and does not save the unit again until it changes |
| `CleanStopLosesNothing` | After a clean stop, `registry.db` and the shutdown manifest hold the state the unit stopped in |
| `FencedWrites` | A save written by a lost owner is never newer than the state the current owner resumed from. The lost owner may still run (a cut region, a node declared dead that is not), and its late save (`StaleReceive`) must not replace the save of the timeline that went on. The partition models had this as SaveCatalog's `FencedWrites` |

## Configurations

| Config | Result | What it shows |
| --- | --- | --- |
| `Validated.cfg` | pass | The code: group commit, final saves, closing the grids at the final save. 4 versions, 2 crashes, 1 node loss, 1 cut |
| `ValidatedLarge.cfg` | pass (manual) | The same with 6 versions, 3 crashes, 2 losses, 2 cuts |
| `AckBeforeCommit.cfg` | violates `NoAckedLoss` | The code before SE-2942: a periodic save (`durable=0`, SE-2893) was answered at once and committed by the next persist. A crash in between loses an answered save |
| `NoFinalSaves.cfg` | violates `CleanStopLosesNothing` | A clean stop that ignores units completes with the unit's last periodic save, older than its state |
| `SimulateAfterFinal.cfg` | violates `CleanStopLosesNothing` | An owner that keeps simulating after its final save: the stop keeps a state older than the one the unit ended in |
| `Unfenced.cfg` | violates `FencedWrites` | A Registry that keeps any newer stamp: the lost owner's late save replaces the save the new owner resumed from |

## Code

| Model | Code |
| --- | --- |
| `Send` | `GhostGrids.TickUnitSaves` (periodic), `GhostGrids.FinalPass` and `SendFinal` in `Shared/Cluster/GhostGrids.Final.cs` (final, retried every second) |
| `closed` | `FinalPass`: `CloseNow(grids)` right after the capture |
| `Receive` | `GatewayRegistry.SaveUnit` in `ClusterRegistry/UnitOwnership.cs` |
| `waiting`, `Flush` with `Answer` | `CommitUnitSave` in `ClusterRegistry/UnitSaveDurability.cs`: the group commit, once per `CLUSTER_UNIT_SAVE_COMMIT_MS` |
| `RegistryCrash` | A Gateway restart on `registry.db` |
| `TakeOver` (`NodeLoss`, `Expire`) | `ReconcileUnits` and `ReassignTarget`; the new owner's `Saved` is null at its epoch (`believed = 0`) |
| `epoch`, `StaleReceive` with `Fenced` | `SaveUnit` refuses a node with `UnitNodeLost` (unregistered, another process epoch, Dead or Empty) and any node that is neither the row's `Owner` nor its `Previous`; self-test `unit-save-fenced` |
| `memFinal` | `UnitSave.Received` later than `ShutdownStarted`, at the row's epoch (`UnitStopsClean`) |
| `Complete` guard | `ShutdownDirtyState` lists `unit:N` (`UnitShutdownDirty`); the node reports Empty only after `GhostGrids.FinalSavesWritten` |
| `manifest` | `ShutdownMarker.Units` (`UnitManifest`), checked at start by `UnitsMatchManifest` in `IsWarmShutdown` |

## Findings

1. **An answered periodic save could be lost** (`AckBeforeCommit.cfg`). The trace: save, answer, Registry
   crash before the persist, and the owner never sends that state again
   because it believes it saved. Fixed by the group commit.
2. **A clean stop did not wait for units** (`NoFinalSaves.cfg`). Fixed by the final saves and the
   `unit:N` dirty entries.
3. **The final save must close the unit** (`SimulateAfterFinal.cfg`). Found while checking the
   fix: a unit that keeps simulating after its final capture ends the stop newer than its save.
   The node closes the unit's grids at the capture.
4. **A new owner starts with nothing saved.** The first draft let `TakeOver` keep the old owner's
   belief, which broke `NoAckedLoss`. The code clears `Saved` at a new epoch, and the model now
   does the same.

## Running

```
Models/check.sh UnitSaves            # the CI runs
Models/check.sh UnitSaves --all      # with ValidatedLarge
```

`Validated.cfg` reaches 114,590 distinct states, `ValidatedLarge.cfg` 3,255,394 (8 s).
