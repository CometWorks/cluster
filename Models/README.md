# Models

Formal models of the cluster's protocols, written in TLA+ and checked with TLC. A model describes a
protocol: units, nodes, leases, generations, messages, saves. It has no entities, physics or
serialization. TLC then walks every reachable state of a small configuration (two or three nodes, one
or two transfers, a few crashes) and reports the shortest sequence of steps that breaks a property.
The rigs sample such sequences; TLC enumerates them.

The models are documentation and tests. Nothing here changes how the cluster or Quasar behaves.

| Model | Covers |
| --- | --- |
| [NodeLifecycle](NodeLifecycle/README.md) | Node registration and epochs, heartbeats and leases, the lease sweep and a Registry stall, fencing of a node the Registry gave up on, close and drain, respawn |
| [TrashCleanup](TrashCleanup/README.md) | Vanilla trash marking and removal while a unit's grids start on a node, and the reconnect window of a loose head |
| [WaLedger](WaLedger/README.md) | The World Authority's banking ledger, store payments and contracts, with blocking and with asynchronous node commands, the ledger cost of safe-zone commands, and the offline rate broadcasts on its ordered link |
| [ClusterPhases](ClusterPhases/README.md) | Cluster phases, warm and recovery start, graceful and emergency stop with the clean-shutdown marker, and a Gateway restart on the Registry's last flush |
| [VoxelJournal](VoxelJournal/README.md) | Voxel edit ordering, base installation, compaction, crash recovery and the voxel fence before a unit's grids load |
| [RegionLinkLoss](RegionLinkLoss/README.md) | Multi-region link loss: the hold timers of the Registry, the relays and the Gateway, the return inside the window and the takeover from save copies |
| [Maintenance](Maintenance/README.md) | Planned simulation pause, replacement, Gateway crash and verified resume |
| [OnlineRoll](OnlineRoll/README.md) | The online roll of a managed deployment: rollback, confirm, the Gateway-only confirm, and the World Authority swap onto the warm standby against the revisions the Registry admits |
| [GhostFlip](GhostFlip/README.md) | Design model for SE-2837, built in SE-2850 to SE-2852, SE-2880 and SE-2939 (`UnitOwnership.cs`, `UnitNodeState.cs`, `GhostGrids.Shadow.cs`, `.Flip.cs`, `.Offline.cs` and `.Lifecycle.cs`): ownership of a grid group as the unit of simulation, the flip announced for wall time T with its ack and end marker, the recovery of a frozen group through the Registry, node loss, offline units, in `UnitLifecycle.tla` the creation, merge, split and end of units, in `OfflineCleanup.tla` the removal of an offline encounter unit (SE-2130, `OfflineNpcCleanup.cs`), and in `FlipMail.tla` the programmable block messages sent to a unit during a flip (SE-2963, the holds in `IgcDeliveryService.cs`) |
| [GhostDiscovery](GhostDiscovery/README.md) | A delayed view of a nearby grid cannot replace a local simulation or a shadow, and a silent node's grids stay in view. |
| [UnitSaves](UnitSaves/README.md) | SE-2942 (`UnitSaveDurability.cs`, `UnitOwnership.cs` `SaveUnit`, `GhostGrids.Final.cs`): a unit's saves on the Registry, the group commit before the answer, takeover after a node or link loss, a Registry crash, and the final saves of a clean stop with its marker |
| [CharacterUnits](CharacterUnits/README.md) | SE-2940 (`ClusterRegistry/CharacterUnits.cs`, `DirectGateway.CharacterUnits.cs`, `Shared/Cluster/CharacterUnits.cs`): a player's character as a unit of its own, the Registry's row by the nodes' body reports, the join's route, the client following its body through a carrier's flip, log-off, death and respawn, and a dead player's rejoin once a rotation made its node the hot spare |
| [KeepRunning](KeepRunning/README.md) | SE-3262 (`UnitKeeper.cs`): which units stay loaded for their online owner with nobody near, when a node moves or pauses one, and when it starts again. SE-3364 (`UnitGroupMoves.cs`): when a unit moved for load comes back to a nearer player |
| [KeepLoaded](KeepLoaded/README.md) | SE-3366 (`UnitHold.cs`, `Shared/Cluster/KeepLoaded.cs`): a shipyard in use and its station stay loaded with nobody on the server, until the queue has ended |
| [ContactSwarm](ContactSwarm/README.md) | SE-3476 (`UnitSwarms.cs`, `ContactPairs` in `UnitPlacement.cs`): units linked by contact courses come onto one node, and the contact rule moves each of them once at most while the swarm stays the same |
| [BodylessDrain](BodylessDrain/README.md) | Adoption of a dead player during node retirement (`SwitchClientsOff`, `SwitchBodyless`, `ScaleInPass`) |

SE-2946 deleted the partition code and retired the models that covered only partitions: Handover,
with the trace validation of handover rig results in `Traces/`, SaveCatalog and OfflinePartitions.
Its two modules of the offline rate broadcasts moved to WaLedger. The last commit that has them is
`f8be0742` (for example `git show f8be0742:Models/Handover/README.md`).

## Running

Java 17 or newer is the only requirement. The TLA+ tools are downloaded on first use.

```
Models/check.sh                      # every CI run of every model
Models/check.sh --all                # the manual (larger) runs too
Models/check.sh GhostFlip               # one model
Models/check.sh GhostFlip/Validated.cfg # one configuration
```

Each run prints one line: `PASS` or `FAIL`, the configuration, what was expected, the states TLC
generated and the distinct ones, and the run time. The exit code is 0 when every run ended as
expected. A run expects either no error or the violation of one named property. The second kind
keeps a known defect reproducible: it fails when the model stops finding it.

TLC's log of each run, with the counterexample, is at `$MODELS_STATE_DIR/<Model>/<configuration>/tlc.log`.
`Models/trace.py <tlc.log>` prints it as one line per step with the variables that step changed.
`MODELS_STATE_DIR` defaults to `${TMPDIR:-/tmp}/cluster-models`, `MODELS_HEAP` to `4g` and
`MODELS_WORKERS` to `4`. TLC's state files never go into the repository.

`check.sh -j N` runs N configurations at a time, each with `MODELS_HEAP` and `MODELS_WORKERS`, so
size the three together to the machine. Each run gets its own Java temp folder: TLC unpacks the
standard modules there, and runs that share one can fail to parse.

`get-tlc.sh` downloads `tla2tools.jar` into `Models/.tools/` (ignored by git) and checks its SHA-256.
The version and the hash are pinned at the top of that script; change both to upgrade.

CI runs `Models/check.sh <Model>`, one job per model folder (GhostFlip and WaLedger are split into several with
`--part K/N`), on every pull request that touches `Models/` (`.github/workflows/models.yml`).

## Keeping the models current

A model is only worth its runs while it describes the code on `main`. A PR that changes code a model
covers (each model's README maps its variables and actions to code locations) updates the model, its
configurations and that map in the same PR. Use the model to validate the change too: model the new
behavior first, run `Models/check.sh <Model> --all`, and treat an unexpected violation as a defect in
the change. CI only runs the models when `Models/` changes, so a code-only PR gets no model check.

## Conventions

Layout:

- One folder per model: `<Name>/<Name>.tla`, its configurations (`*.cfg`), `runs.txt` and `README.md`.
- `runs.txt` lists the runs, one per line: `<configuration> <module> <pass|violates:Property> <ci|manual>`.
  All `ci` runs of a model together finish in a few minutes on a CI runner. Larger runs are `manual`,
  and their results are recorded in the model's README with the date and the machine.

Sources:

- A model follows the design documents (`clustering-plan/Plan`, `Docs/`) and the code. Where they
  disagree, the model follows the code and its README lists the difference.
- The README maps every variable and every action to a document section and a code location
  (file and member, no line numbers: they go stale).

What a model contains:

- The durable state, and separately what a process holds in memory and loses in a crash.
- Messages as a set that is never emptied. A request in the set can be handled at any later time and
  any number of times, which covers delay, duplication and reordering. A request that is never
  handled is a lost one.
- The failure actions of its area: process crash and restart, timeouts, and for multi-region a link
  cut and delay. Each kind of failure has a constant that bounds how often it happens, so the state
  space stays finite and liveness can be checked ("failures stop eventually").
- History variables (`...Ever`) where a property talks about the past. They are never read by an action.

Variants:

- A constant of type BOOLEAN switches each fix or design alternative on and off: `FALSE` is `main`,
  `TRUE` is the fix. The README says which pull request or ticket the constant stands for.
- For every defect a model finds or reproduces there is a configuration that expects its violation on
  the unfixed variant, and the configuration with all fixes on must pass every property.
- When a fix is merged, its constant and the configuration of the unfixed variant are removed.

Properties:

- `TypeOK` in every configuration.
- Safety as invariants, named after what they promise (`OneSimulating`), numbered S1, S2, ... in the
  README. Liveness as temporal properties under `FairSpec`, numbered L1, L2, ...
- Fairness only on what the system keeps doing by itself (its loops and handlers). Failures and
  operator actions carry none.
- Deadlock checking is off (`CHECK_DEADLOCK FALSE`): a behavior that has run out of failures and
  work ends, and that is not an error.

A violation:

- First check it against the code. If the code prevents the step TLC took, the model is wrong: fix
  the model and note the guard in the README.
- If the code allows it, file a ticket with the counterexample attached, add the constant for its
  fix and the configuration that expects the violation, and where feasible a rig scenario that
  replays the trace.

Style:

- Plain TLA+. PlusCal only where a sequential algorithm reads better that way; the translation is
  committed with it.
- Each action is named after the code member or protocol step it models, with a one-line comment
  when the name does not say it.
- Lines up to 100 characters.

## Idioms that worked

From the Handover model, retired in SE-2946; `Handover/Handover.tla` at `f8be0742` shows each of them.

- Read the code before the plan documents and write the differences into the model's README. The
  handover differs from Partitioning.md §6.2 in who drives the steps and in what is durable.
- Requests are records in a set that only grows. A handler is enabled for any request in the set
  whose addressee is up, so every request can be handled late and more than once.
- Answers are "the newest answer to this kind of call": sending a call removes the old answer, and a
  handler replaces it. The caller's step waits for an answer; a separate, unfair step lets it give up.
  This needs no call ids, so the state space stays finite however often a call is retried.
- Give each handler and each protocol step its own named action (`OnCapture`, `GwCommit`). TLC names
  the steps of a counterexample after them.
- A process that runs one thing at a time gets one record with a `phase` field (`gw`, `rc`), reset to
  an idle value by its crash action.
- Bound every failure with a constant and count it in a variable (`nodeCrashes`, `spurious`).
  A failure that the system cannot tell from slowness (a timeout of a running node) is counted; a
  failure with a visible cause (the node is down, the call was refused) is not, and gets fairness.
- State what another model owns as an assumption in the README and keep it out of the actions
  (Handover: a node whose lease lapsed has stopped).
- While exploring, check one invariant per run: TLC stops at the first violation it meets. A run
  with a single switch off shows which properties that fix carries.
- Declare `NodeSymmetry == Permutations(Nodes)` and use `SYMMETRY` in safety configurations. Never
  in a configuration that checks liveness: TLC can miss violations there.
- Name configurations after the variant and what they show: `Fixed.cfg`, `FixedLive.cfg`, `Main.cfg`,
  `Main<Defect>.cfg` for a run that expects a violation, and a suffix such as `ThreeNodes` or
  `TwoTransfers` for the larger manual ones.

## Run times

The retired Handover model on sirius (8 workers, 8 GB heap), as a guide for sizing a configuration:

| Bounds | Distinct states | Safety | Liveness |
| --- | --- | --- | --- |
| 2 nodes, 1 transfer, 1 node crash, 1 Gateway crash, 1 spurious failure | 160,000 | 2 s | 20 s |
| 2 nodes, 1 transfer, 2 node crashes, 1 Gateway crash, 1 spurious failure (symmetry) | 730,000 | 4 s | |
| 3 nodes, same (symmetry) | 1,700,000 | 11 s | |
| 2 nodes, 2 transfers, 1 node crash, 1 Gateway crash, 1 spurious failure (symmetry) | 16,300,000 | 155 s | |

A second transfer costs a factor of about 100, a second crash about 5. Liveness takes about ten times
as long as safety on the same bounds and cannot use symmetry, so its CI configuration stays at the
smallest bounds. On a 4-core CI runner expect two to three times these times.

## A new model

Copy `Template/` to `<Name>/`, rename the files and the module, fill in the README sections, write
`runs.txt` and add the model to the table at the top. `check.sh` finds every `Models/*/runs.txt` by
itself; the lines marked `ci` are the CI set.
Start with the smallest configuration that shows the protocol's normal run, add the failure actions
one at a time, and keep an eye on the state count after each: a constant raised by one usually
multiplies it by ten or more.
