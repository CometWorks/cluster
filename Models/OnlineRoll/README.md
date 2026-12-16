# OnlineRoll

The online roll of a managed deployment (SE-2095) with its rollback and confirm (SE-2097, PR 326). The regular slots
move to a candidate one at a time. The World Authority moves by a swap onto the warm standby (SE-2096). The Registry
admits a node only on a revision it admits. Two revisions: `old`, the deployment's at the start, and `new`, the
candidate. One roll per behavior.

Sources: the 0.3.63 release tree (6b8cef04, on main dcb85fbd: PR 326, PR 363), `ClusterRegistry/ManagedRoll.cs`, `WorldAuthoritySwap.cs`,
`Docs/Gateway/ManagedDeployment.md` "Roll", `Docs/Gateway/WorldAuthoritySwap.md`; Quasar `Quasar.Host/NodeActualizer.cs`
(the standby restart).

## State to code

| Variable | Code |
| --- | --- |
| `dep` | `ManagedDeployment.Revision` (registry state; `RollBack` and `ConfirmRoll` persist and flush) |
| `roll` | `ManagedRollState`: `State`, `Back`, `GatewayOnly`, `From` |
| `grev` | `GatewayRevision` (SE-2104) |
| `plan`, `wplan` | `NodeSlotPlan.Revision` of the regular and World Authority slots; `"none"` is null, the deployment's own |
| `run` | the revision a regular node's incarnation proved (`RunningRevision`); `"down"` while its slot is replaced |
| `wrun`, `wrole` | the bundle a World Authority slot's process runs, and whether it is the World Authority, a parked standby, exiting after a swap, or down |

| Action | Code |
| --- | --- |
| `RollStart` | `POST /admin/v1/roll`; `PointStandbys(candidate)` |
| `RollStep` | `StartRollStep`: a spare, or the oldest serving node recycled into one, assigned the target; drain and Host restart in one step |
| `RollEnd` | `StartRollStep` when every regular slot is live on the target: `EndRoll` Rolled, or RolledBack with every plan cleared |
| `RollAbort`, `RollResume` | a failed gate, a step timeout or `roll/abort`; `roll` with the same candidate |
| `RollBack` | `ManagedRoll.RollBack`: refused while the World Authority runs the candidate, and until a standby is parked; `PointStandbys(null)` |
| `Confirm` | `ManagedRoll.ConfirmRoll`: needs a Rolled round, a parked standby on the previous deployment revision for two-WA deployments, every regular slot live and the World Authority on the candidate; every plan names the candidate |
| `GatewaySwapCand`, `ConfirmGateway` | SE-2104's swap onto a candidate that changes the Gateway alone; `ConfirmGatewaySwap` (`gatewayOnly`) |
| `NodeCrash`, `NodeSpawn` | a regular node dies; Host starts its slot from the bundle the plan names |
| `WaSwap` | `POST /admin/v1/wa/swap` (`SwapRefusal`). The promotion registers the standby, so a revision the Registry does not admit fails the swap. Since SE-2502 `SwapRefusal` also asks `StandbyRevisionRefusal`: the standby's `DeploymentRevision` (from its join) against `AssignedRevision` of its slot's plan |
| `WaExit`, `WaSpawn` | the old World Authority exits after the swap; Host starts the slot as a standby from its plan's bundle |
| `WaRestart` | `NodeActualizer`: a parked standby whose plan names another bundle is restarted (SE-2155) |

`Admitted` is `ManagedRoll.RevisionAdmitted`: the deployment's revision, the candidate unless the round is RolledBack,
and after a Gateway-only confirm the revision before it.

## Properties

| Id | Name | Meaning |
| --- | --- | --- |
| R1 | `NodesAdmitted` | every serving regular node runs an admitted revision, so its next registration is not refused |
| R2 | `WaAdmitted` | the World Authority runs an admitted revision |
| R3 | `BackIsClean` | a RolledBack deployment plans nothing on the candidate, so Quasar may drop it from the Hosts |

## Switches

| Constant | Code | Other value |
| --- | --- | --- |
| `GwChange` | either | TRUE: the candidate changes the Gateway alone and no round runs |
| `RollbackChecksWa` | TRUE | FALSE: rollback while the World Authority runs the candidate |
| `ConfirmChecksWa` | TRUE | FALSE: confirm while the World Authority runs the old revision |
| `GwOnlyAdmitsFrom` | TRUE | FALSE: a Gateway-only confirm stops admitting the revision the nodes still run |
| `SwapChecksPlan` | TRUE (SE-2502) | FALSE: a swap may promote a standby that does not run the revision its slot's plan names |

## Runs

`check.sh OnlineRoll`, Linux, 2026-12-07.

| Configuration | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- |
| `Main.cfg` | violates R2 `WaAdmitted` in 7 steps ([SE-2502](https://tasks.cometworks.se/tasks/SE-2502)) | 2,039, 630 | 1 s |
| `Fixed.cfg` | R1 to R3 hold | 4,961, 1,080 | 1 s |
| `FixedRollbackNoWaCheck.cfg` | violates R2: a rollback that ends with the World Authority on the candidate | 2,808, 739 | 1 s |
| `FixedConfirmNoWaCheck.cfg` | violates R2: a confirm that leaves the World Authority on the old revision | 765, 274 | 1 s |
| `GatewayOnly.cfg` | R1 to R3 hold | 733, 210 | 1 s |
| `GatewayOnlyNoFrom.cfg` | violates R1: the nodes still on the old revision are no longer admitted | 29, 20 | 1 s |

## Finding: SE-2502

`Main.cfg`, 7 steps: the roll starts and Host restarts the parked standby on the candidate. Then a rollback starts
(the World Authority runs the old revision, a standby is parked) and points the standby back at the old bundle. Before
Host restarts it, a World Authority swap promotes it: `SwapRefusal` does not look at the standby's revision, and the
candidate is still admitted while the rollback runs. The round ends RolledBack, because it checks only the regular
slots, and the World Authority runs a revision that is no longer admitted. The window is one Host poll. `Fixed.cfg`
refuses such a swap (`SwapChecksPlan`), which the code does since SE-2502 (`StandbyRevisionRefusal`, self-test `managed-roll-back`).
A standby of a build before SE-2502 sends no revision and is not judged, so the window stays open for those.

After a confirm the same swap is onto the old revision, which is no longer admitted, so the promotion fails and the
swap changes nothing.

## Left out

- The health gates (SE-2498's sim-speed gate, PR 363, among them), the settle wait and the step timeout. A failed gate
  is `RollAbort`, which may happen at any step.
- Spares and the recycle's drain: a step replaces one slot.
- The Gateway's own swap during a round (it is taken into the confirm), and a second roll after a confirm.
- A Gateway restart: the roll record and the deployment's revision are in the registry state, which `RollBack` and
  `ConfirmRoll` flush. A Gateway restarted from its own bundle keeps the confirmed revision.
- A Host that still polls with the old revision after a confirm, until Quasar promotes the candidate there.
- Whether the swap's promotion re-checks admission. The model assumes it does; without that the window of SE-2502 also
  opens after a RolledBack round.

## Regional rotation

Regional.tla checks the choice of a receiver separately for two regions. The
same rule applies going forward and back. Each region has one drain left
(`pending`). `spare` denotes regions with a ready spare on the target build.
`links` denotes healthy regions as observed by the Registry. `Change` lets
either set change between steps. `Drain` maps to the link check and spare
selection in `StartRollStep`. `last` records the decision at that instant,
so a later outage cannot invalidate a legal choice. RegionalBefore allows
the former remote fallback. Regional requires all links and a local spare.
The model does not predict failures after the drain starts.

`SpareRecovery.tla` covers a serving node crash during a spare restart.
`ready` tracks available spares. `designated` counts the fixed managed slots
reserved as spares per host, including those restarting. `Promote` maps to
`GatewayRegistry.PromoteSparesForDeadNodes`. The old fallback could take
the other region's spare and return the dead slot as a second local spare.
`LocalCapacity` checks that each host keeps its original count. When the
local spare is unavailable, normal recovery claims handle the lost partitions.

`Thaw.tla` expands the end of a World Authority swap. In
`DirectGateway.SendFrozenFrames`, each `Drain` takes one queued frame.
Submission to the link can fail at any point, including after a burst.
`late` records crossing the freeze deadline. `Finish` maps to the
completion decision in `RunWorldAuthoritySwap`. Before the check, even
a partial drain could report success. The model checks local submission
and elapsed time. It makes no claim about delivery after submission.

`SwapTail.tla` follows a storage from roll admission to the Registry's
decision to close the serving World Authority. `Edit` advances the
reported journal tail. `Compact` publishes a base covering that tail.
`Advance` checks the catalog in `StartRoll`, `SwapRefusal` and again
under the Registry lock at close. An edit during rotation or settling
can invalidate an earlier check. The model ends at the close decision.
It does not cover unreported writes, changes after close, stale files
in a previously used standby, or crash failover.

`Serving.tla` expands the interval between a promoted authority proving
its revision and its first serving heartbeat. The previous slot can park
during that interval. `accepted` represents acting on the revision in
`RollBack` or `ConfirmRoll`. Both use `WorldAuthorityRevision`, which
also supplies the authority's running revision in `RollStatusCore`.

`Reports.tla` follows one origin and subsystem during a freeze.
`Report` is a full periodic report in `FrozenReports`. Values 1 and
2 represent distinct wire frames. A repeated value has no effect on
the reported state. `Command` represents all traffic outside the list,
including deltas. `Accurate` preserves every command and the latest
state. `Distinct` rejects repeated identical reports between changes.

`RetentionStart.tla` models scheduling in `DirectGateway.CollectSaveCatalog`.
`first` is true until the first scheduled pass. `ready` represents
`GatewayRegistry.ReadyForFirstRetention` and `swapping` samples the
swap flag at dispatch. A swap can still start during a running pass.
Manual collection and the retention policy itself are outside this model.

`ManagedHosts.tla` checks the input to the regional hold and spare
models. Two slots report the same machine name. `Join` maps to
`GatewayRegistry.RegisterNode` or loading the same managed generation.
`registered` holds the host IDs used by `LinkLossHeld` and
`PromoteSparesForDeadNodes`. `Lapse` is a cut inside the far host's
hold window with a spare available only at home. Using the machine name
loses the hold and makes the home spare look local to the far slot.
