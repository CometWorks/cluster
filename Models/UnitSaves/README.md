# UnitSaves model

`UnitSaves.tla` models the durability of one unit's auto-save
([SE-2942](https://tasks.cometworks.se/tasks/SE-2942)). The owner node saves the unit when it
changed. The Registry keeps the newest save in memory, commits it to `registry.db` and answers the
node. A Registry crash falls back to the last commit. A node loss, or a region link loss whose
window runs out, gives the unit to a main-host node that resumes from the Registry's save. A clean
stop writes a final save of the unit before it completes. A version number stands for the unit's
state; every `Tick` of the simulation makes a newer one.

Unit saves are rows of the Registry (see `Docs/Gateway/StateDurability.md`, "Unit saves"), so this is a separate,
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
| `StopCompletes` | A stop that began completes (`FairSpec`), also when a grant out of the owner lost its target meanwhile |

## Configurations

| Config | Result | What it shows |
| --- | --- | --- |
| `Validated.cfg` | pass | The code: group commit, final saves, closing the grids at the final save. 4 versions, 2 crashes, 1 node loss, 1 cut |
| `ValidatedLarge.cfg` | pass (manual) | The same with 6 versions, 3 crashes, 2 losses, 2 cuts |
| `AckBeforeCommit.cfg` | violates `NoAckedLoss` | The code before SE-2942: a periodic save (`durable=0`, SE-2893) was answered at once and committed by the next persist. A crash in between loses an answered save |
| `NoFinalSaves.cfg` | violates `CleanStopLosesNothing` | A clean stop that ignores units completes with the unit's last periodic save, older than its state |
| `SimulateAfterFinal.cfg` | violates `CleanStopLosesNothing` | An owner that keeps simulating after its final save: the stop keeps a state older than the one the unit ended in |
| `Unfenced.cfg` | violates `FencedWrites` | A Registry that keeps any newer stamp: the lost owner's late save replaces the save the new owner resumed from |
| `GrantLost.cfg` | pass | The code (SE-2943): two grants out of the stopping owner lose their target; the owner sends its final state again at each new epoch |
| `GrantLostStuck.cfg` | violates `StopCompletes` | The code before SE-2943: a final save once answered is not sent again, and the stop waits for a save at the new epoch forever |
| `EmptyAnswer.cfg` | violates `NoAckedLoss` | The code before SE-3453: the empty 200 of a Gateway that closes its listener counted as a stored save |
| `EmptyAnswerStop.cfg` | violates `StopCompletes` | The same for a final save: the owner never sends it again, and the stop waits for it |

## Carrier saves

`CarrierSave.tla` checks the interval between ordinary saves. The position represents the
sampled passenger list of one ship, including seat changes. A sample can arrive during an
older write. `Covered` requires either a pending save or a matching snapshot in flight or
on disk. Losing the node before commit can still roll back the latest change.

| Configuration | Expected result |
| --- | --- |
| `CarrierSave.cfg` | `Covered` holds across changes, retries and late completions |
| `PeriodicOnly.cfg` | `Covered` fails on boarding without scheduling a save |
| `LostRetry.cfg` | `Covered` fails if a failed write clears the request |

## Bodies aboard

`ParkCopy.tla` checks a park under a player who stands on the unit. The body stays live on the node and changes on.
After the player's logoff the unit loads on another node, and the Registry's duplicate guard keeps one of two living
copies: the one aboard the unit. `StopBody.tla` checks one body at a clean stop, aboard a unit or alone, whose player
moves items and steps on or off up to the last moment. After the stop it must be in exactly one save, in the one its
character row names, and as it was at the stop.

| Configuration | Expected result |
| --- | --- |
| `ParkControlledFALSE.cfg` | the newest state of the body survives |
| `ParkControlledTRUE.cfg` | `NewestSurvives` fails: the copy in the parked state replaces the live body |
| `StopBody.cfg` | `InOneSave` holds |
| `FinalWithoutControlled.cfg` | `InOneSave` fails: a final state that leaves out the bodies players control drops them, since nothing else saves them |
| `ClosedUnheard.cfg` | `InOneSave` fails: a Registry that ignores a Closed node's reports misses the last save of a body alone and a boarding since the last heartbeat |

## Code

| Model | Code |
| --- | --- |
| `CarrierSave.Sample` | `CharacterUnits.Update` compares the carrier, character and seat per client. `GhostGrids.CarrierChanged` schedules the affected units. |
| `CarrierSave.Capture`, `Commit`, `Fail` | `GhostGrids.TickUnitSaves` clears the request only after capture. The `SaveUnitNow` callback requeues a failed passenger save in the same epoch. A save requested within `unit.passengerSaveSeconds` of the last one waits for the rest of it, still requested. |
| `ParkCopy.Park` | `GhostGrids.ParkUnit` in `GhostGrids.Offline.cs` with `CaptureLoose(unit, controlled: false)`; `CloseLoose` leaves the controlled bodies live. |
| `ParkCopy.Guard` | `GatewayRegistry.DuplicateIgnored` and `AuthoritativeCopy`, `CharacterUnits.CloseCopy` |
| `StopBody.Final` | `GhostGrids.FinalPass` with `CaptureLoose(unit)`, controlled bodies included; `CharacterUnits.AtFinal` keeps reporting them aboard after the grids closed |
| `StopBody.Report` | `CharacterUnits.Update`; `GatewayRegistry.ReportCharacters` takes a Closed node's living bodies while their rows name it; self-test `character-closed-reports` |
| `StopBody.Empty` | `CharacterUnits.FinalReported`: the Registry answered a sample taken after the final saves, with a new save of every body alone |
| Plugin state in `Send` | `SaveUnitNow` snapshots only the built-in timers. `FinalPass` captures the plugin states once before close. `SendFinal` reuses them on retries and `GhostGrids.Resume` restores them after materialization. |
| `Send` | `GhostGrids.TickUnitSaves` (periodic), `GhostGrids.FinalPass` (`TakeFinals`) and `SendFinal` in `Shared/Cluster/GhostGrids.Final.cs` (final, retried every second); one request per unit at a time (`Saving`, `FinalSave.Writing`) |
| `LatePark` | `UnitNodeState.Apply` rejects unloads once the final pass starts. The heartbeat checks under the same lock that `UnitService.Owned` takes for the final pass. An earlier park leaves the simulated set before the pass takes its snapshot. `LatePark.cfg` reproduces an empty park overwriting the final save. |
| `sentEpoch`, the `ResendAtNewEpoch` branch of `Send` | `FinalSave.Epoch`; `FinalUnitStep.Decide` (`Shared/Cluster/FinalUnitStep.cs`) answers `Resend` in `FinalPass` and `FinalSavesWritten`, which send the state again once the send still out is answered |
| `GrantLost` | `ReconcileUnits`: a grant whose target is lost goes back to the owner at a new epoch (`SetUnitOwner(row, row.Owner, row.Next)`) |
| `uepoch`, `memEpoch`, `diskEpoch` | `UnitRow.Epoch`; `UnitSave.Epoch`, the row's epoch when `SaveUnit` received the save |
| `closed` | `FinalPass`: `CloseNow(grids)` right after the capture |
| `Receive` | `GatewayRegistry.SaveUnit` in `ClusterRegistry/UnitOwnership.cs` |
| `waiting`, `Flush` with `Answer` | `CommitUnitSave` in `ClusterRegistry/UnitSaveDurability.cs`: the group commit, once per `CLUSTER_UNIT_SAVE_COMMIT_MS` |
| the save in memory after `Flush` | The row's stamp, epoch and other facts; the body of an offline unit's save is read from its committed row (`ClusterRegistry/UnitSaveTexts.cs`, SE-3427), so memory never names a body the disk doesn't hold |
| `RegistryCrash` | A Gateway restart on `registry.db` |
| `ClosingAnswer` with `EmptyAnswerCounts` | `DirectGateway.Stop` closes the listener (a swap, "Cluster Gateway restart"). Since SE-3453 `ClusterHttp` turns its empty 200 into a lost connection, and `GhostGrids.RequireStored` wants the Registry's `kept` in the answer; self-test `closing-listener` |
| `TakeOver` (`NodeLoss`, `Expire`) | `ReconcileUnits` and `ReassignTarget`; the new owner's `Saved` is null at its epoch (`believed = 0`) |
| `epoch`, `StaleReceive` with `Fenced` | `SaveUnit` refuses a node with `UnitNodeLost` (unregistered, another process epoch, Dead or Empty) and any node that is neither the row's `Owner` nor its `Previous`; self-test `unit-save-fenced` |
| `memFinal` | `UnitSave.Received` later than `ShutdownStarted`, at the row's epoch (`UnitStopsClean`) |
| `Complete` guard | `ShutdownDirtyState` lists `unit:N` (`UnitShutdownDirty`); the node reports Empty only after `GhostGrids.FinalSavesWritten`, and the Registry refuses it until the save at the row's epoch is in (`UnitsHoldingEmpty`) |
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
5. **A grant that lost its target stalled the stop** (`GrantLostStuck.cfg`, SE-2943). A Closed owner
   took the unit's final state while a grant out of it was pending; the target died and the unit
   came back at a new epoch. The owner counted its save of the old epoch as done, the Registry
   refused its Empty report, and the drain deadline killed it: the stop ended dirty. The final pass
   now sends that state again at the new epoch. Found while checking the fix: a resend may not go
   out while a save the Registry holds for the group commit waits, or the answer to that older save
   ends the resend, and the code sends one save per unit at a time anyway. Self-test section
   `unit-grant-lost-closed`.
6. **An empty 200 passed for a stored save** (`EmptyAnswer.cfg`, `EmptyAnswerStop.cfg`, SE-3453). .NET's
   `HttpListener` ends the open requests with it when it closes. The owner now sends the save again.

## Running

```
Models/check.sh UnitSaves            # the CI runs
Models/check.sh UnitSaves --all      # with ValidatedLarge
```

`Validated.cfg` reaches 63,425 distinct states, `ValidatedLarge.cfg` 1,840,694 (6 s), `GrantLost.cfg`
9,793 (fewer than with the fence alone since SE-2943: one save per unit at a time).

### A final save that arrives before the flip is committed

`FinalEarly.tla` models a unit that goes back to its previous node during a stop (SE-3243). That node takes the final
state at the new epoch, and the save can arrive before the Registry has committed the flip. The Registry also takes a
save of the owner before the last flip, so it stored this one with the old epoch and the node never sent it again.

| Config | Result | What it shows |
| --- | --- | --- |
| `FinalEarlyTRUE.cfg` | pass | The code: the save names its epoch and is refused until the commit, so the node sends it again |
| `FinalEarlyFALSE.cfg` | violates `StopCompletes` | The code before SE-3243: the stop waits for a save at the new epoch until the drain's time limit |

| Model | Code |
| --- | --- |
| `Send` | `GhostGrids.SendFinal`, `UnitOwnership.SaveUnit` with `unitEpoch` (`FinalSave.Epoch`) |
| `Commit` | `UnitHeartbeat` on the target's `Sim` report |
| `Empty` | `UnitsHoldingEmpty` |

### Grids removed or split off just before shutdown

`FinalEnd.tla` models one unit with two grids, its root and another one, and a save at its current epoch. `Delete`
removes a grid, before `Close` stops the regular unit pass or after it. `FinalPass` waits for `Resume`, takes and closes
the live grids in `Capture`, or submits an end-only regroup in `End` when none is left. The Registry accepts that end
from the Closed owner at its current epoch, and the row then no longer blocks `Empty`. A save without the root is loaded
as it is, and the first unit pass after the load gives its grids a unit of their own (`GridsOf` and `Regroup` in
`UnitLifecycle.tla`).

`Split` takes blocks off the root as a new grid, which is in no unit until a unit pass places it. The final pass runs
that pass itself (`Place`) before it takes a final state, so the old unit is saved without the blocks only when the new
unit's save has them (`SplitKept`). A pasted grid is the same case without an old unit. The code gives up on this after
30 s, so a Registry that keeps refusing the pass can't hold up the other units' saves; the model has no such failure.

| Config | Result | What it shows |
| --- | --- | --- |
| `FinalEndTRUE.cfg` | pass | The code: the stop completes, and the next start loads the grids that were alive, no deleted one |
| `FinalEndFALSE.cfg` | violates `StopCompletes` | A Closed owner that may not end a unit: the row of a unit without grids can neither end nor get a final save |
| `FinalEndRootGone.cfg` | violates `StopCompletes` | A final pass that reads the unit through its root grid only (before SE-2947): with the root gone the other grid is never saved, and the stop waits for it |
| `FinalEndNewGrid.cfg` | violates `SplitKept` | A final pass that only looks at units (before SE-2968): blocks that split off since the last unit pass are in no save |

| Model | Code |
| --- | --- |
| `live` | `UnitService.GridIdsOf(unit)` that `GhostGrids.LiveGrid` finds |
| `Capture` | `GhostGrids.FinalPass` with `LastGrids`: `UnitGrids`, or the live grids of the unit when the root is gone, through `CaptureGrids`. `ParkUnit` takes the same grids for an unload |
| `Place` | `FinalPass` calling `Regroup` for the live `UnitService.NewGrids()`; `GatewayRegistry.RegroupUnits` takes it from a Closed owner. Units whose final state is taken are left out of that pass |
| `End` | `FinalPass` with `ended`, `GatewayRegistry.RegroupUnits` with ends only |
| `Empty` | `GhostGrids.FinalSavesWritten`, `UnitsHoldingEmpty` |

The rig `Test/unit_final_scenario.py` runs these cases (`delete`, `root` and `split`), and `park` for the unload.

### Node closed while a unit parks

`ParkEmpty.tla` models a node that is closed between an unload and the save of the parked state. The unit leaves the simulated set at the unload, but its grids run on until the park captures them, which waits for the accounting clock (`GhostGrids.ParkUnit`). `Capture` and `Save` are `ParkUnit` and `SaveParked`, `Empty` is `GhostGrids.FinalSavesWritten` followed by `MarkEmpty`. With `ParkHoldsEmpty` FALSE, the code before SE-2944, the node reports Empty meanwhile: the Registry finds a periodic save of the node at the row's epoch and accepts it (`UnitsHoldingEmpty`), and the next owner resumes from that older save. Now `FinalSavesWritten` also waits for `UnitService.UnsavedParks`, within the same patience as the final saves. The model leaves the patience out. Rig: `Test/flip_scenario.py --cases drain-parking`.
