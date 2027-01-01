------------------------------ MODULE UnitSaves ------------------------------
(***************************************************************************)
(* Durability of one unit's auto-save (SE-2942): the owner node saves the  *)
(* unit when it changed, the Registry keeps the newest save in memory and  *)
(* commits it to registry.db, and answers the node. A Registry crash falls *)
(* back to the last commit, a node loss or a region link loss gives the    *)
(* unit to a main-host node that resumes from the Registry's save, and a   *)
(* clean stop writes a final save of the unit before it completes.         *)
(*                                                                         *)
(* A version stands for the unit's state: each Tick makes a newer one.     *)
(* README.md in this folder maps the variables and actions to the code.    *)
(***************************************************************************)
EXTENDS Naturals

CONSTANTS
    MaxTicks,        \* versions of the unit's state the simulation makes
    MaxCrashes,      \* Registry process crashes
    MaxLosses,       \* owner node losses
    MaxCuts,         \* region link cuts
    AckAfterCommit,  \* TRUE: a save is answered once registry.db holds it (group commit).
                     \* FALSE: the periodic save is answered at once and committed by the
                     \* next flush (SE-2893).
    FinalSaves,      \* TRUE: a clean stop completes only once the owner's final save of the
                     \* unit is in the Registry. FALSE: the stop ignores units.
    CloseAtFinal,    \* TRUE: the owner closes the unit's grids when it takes the final state.
                     \* FALSE: it simulates on until it exits.
    MaxReturns,      \* SE-2943: grants out of the owner whose target is lost while the stop drains:
                     \* the Registry gives the unit back to the owner at a new unit epoch
    ResendAtNewEpoch,\* TRUE: the owner sends its final state again at the new epoch.
                     \* FALSE: a final save once answered is never sent again.
    Fenced           \* TRUE: SaveUnit refuses a save from a node that is not the row's owner or the
                     \* owner before the last flip at a live epoch. FALSE: a lost owner's late save is
                     \* kept when its stamp is newer.

VARIABLES
    state,      \* the version the owner simulates
    sim,        \* where the unit is simulated: "region", "main" or "none" (stopped)
    believed,   \* the newest version the owner was told is saved: it saves again only past it;
                \* 0 when it has saved nothing at its epoch (UnitSaveState.Saved = null)
    inflight,   \* the save request on the wire, 0 for none
    final,      \* the request on the wire is the stop's final save
    waiting,    \* a save the Registry holds, not answered yet (group commit), 0 for none
    waitFinal,  \* that save is the final save
    regMem,     \* the Registry's newest save in memory
    memFinal,   \* that save is a final save of the stop (UnitSave.Received after the stop began)
    regDisk,    \* the newest save committed to registry.db
    diskFinal,
    acked,      \* history: the newest version ever answered as saved
    finalAcked, \* the owner's final save was answered
    closed,     \* the owner took the unit's final state and closed its grids: it simulates it no more
    linkUp,     \* the link between the region host and the main host
    phase,      \* "run", "stopping", "down"
    manifest,   \* the clean-shutdown manifest's version of the unit, 0 for none
    uepoch,     \* the unit row's epoch (the owner learns it at once)
    sentEpoch,  \* the unit epoch the owner last sent its final state at, 0 for none
    memEpoch,   \* the row's epoch when the Registry received regMem (UnitSave.Epoch)
    diskEpoch,
    epoch,      \* the owner's process generation: a takeover starts the next one
    resumed,    \* the version the current owner resumed from (1 before any takeover)
    stale,      \* a save of a lost owner still on its way to the Registry, 0 for none
    writer,     \* the owner generation that wrote the Registry's save in memory
    diskWriter, \* the same for registry.db
    cnt         \* budgets used

vars == << state, sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
           regDisk, diskFinal, acked, finalAcked, closed, linkUp, phase, manifest, uepoch, sentEpoch,
           memEpoch, diskEpoch, epoch, resumed, stale, writer, diskWriter, cnt >>

\* The variables the fence adds; actions before it leave them alone.
fv == << epoch, resumed, stale, writer, diskWriter >>

ev == << uepoch, sentEpoch, memEpoch, diskEpoch, epoch, resumed, stale, writer, diskWriter >>

Max(a, b) == IF a >= b THEN a ELSE b

\* The owner and the Registry can talk: a main-host owner always, a region owner over the link.
Reach == sim = "main" \/ (sim = "region" /\ linkUp)

TypeOK ==
    /\ state \in 1..MaxTicks
    /\ sim \in {"region", "main", "none"}
    /\ believed \in 0..MaxTicks
    /\ inflight \in 0..MaxTicks /\ waiting \in 0..MaxTicks
    /\ regMem \in 1..MaxTicks /\ regDisk \in 1..MaxTicks /\ acked \in 1..MaxTicks
    /\ phase \in {"run", "stopping", "down"}
    /\ manifest \in 0..MaxTicks
    /\ epoch \in 1..(1 + MaxLosses + MaxCuts) /\ stale \in 0..MaxTicks

Init ==
    /\ state = 1 /\ sim = "region" /\ believed = 1
    /\ inflight = 0 /\ final = FALSE /\ waiting = 0 /\ waitFinal = FALSE
    /\ regMem = 1 /\ memFinal = FALSE /\ regDisk = 1 /\ diskFinal = FALSE
    /\ acked = 1 /\ finalAcked = FALSE /\ closed = FALSE /\ linkUp = TRUE /\ phase = "run" /\ manifest = 0
    /\ uepoch = 1 /\ sentEpoch = 0 /\ memEpoch = 1 /\ diskEpoch = 1
    /\ epoch = 1 /\ resumed = 1 /\ stale = 0 /\ writer = 1 /\ diskWriter = 1
    /\ cnt = [crash |-> 0, loss |-> 0, cut |-> 0, ret |-> 0]

\* The world simulates the unit until its owner closed it for the final save.
Tick ==
    /\ sim # "none" /\ state < MaxTicks /\ ~closed
    /\ state' = state + 1
    /\ UNCHANGED << sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    regDisk, diskFinal, acked, finalAcked, closed, linkUp, phase, manifest, cnt >>
    /\ UNCHANGED ev

\* TickUnitSaves saves a unit that changed since its last answered save. A Closed node takes the final
\* state of every unit it simulates, closes its grids and sends that state until it is answered
\* (GhostGrids.Final.cs). SE-2943: with ResendAtNewEpoch it sends an answered final state again, once
\* nothing is on its way, when the unit's epoch moved on since (FinalUnitStep.Decide's Resend).
\* The node sends one save of a unit at a time and waits for its answer (GhostGrids.Saving, and the
\* final save's Writing): a save the Registry holds for the group commit is still on its way.
\* The version includes the built-in grid timers. Final saves also contain the plugin
\* handover hints captured before close. A resend carries the same saved bytes.
Send ==
    /\ sim # "none" /\ inflight = 0 /\ waiting = 0 /\ Reach
    /\ \/ state > believed
       \/ FinalSaves /\ phase = "stopping" /\ ~finalAcked
       \/ FinalSaves /\ phase = "stopping" /\ ResendAtNewEpoch /\ sentEpoch # uepoch
    /\ inflight' = state
    /\ final' = (FinalSaves /\ phase = "stopping")
    /\ sentEpoch' = IF FinalSaves /\ phase = "stopping" THEN uepoch ELSE sentEpoch
    \* A resend counts as not answered until it is (Done = 0): a failed one goes again.
    /\ finalAcked' = IF FinalSaves /\ phase = "stopping" /\ sentEpoch # uepoch THEN FALSE ELSE finalAcked
    /\ closed' = (closed \/ (CloseAtFinal /\ FinalSaves /\ phase = "stopping"))
    /\ UNCHANGED << state, sim, believed, waiting, waitFinal, regMem, memFinal, regDisk,
                    diskFinal, acked, linkUp, phase, manifest, cnt >>
    /\ UNCHANGED << uepoch, memEpoch, diskEpoch >>
    /\ UNCHANGED fv

Answer(v, isFinal) ==
    /\ believed' = Max(believed, v)
    /\ acked' = Max(acked, v)
    /\ finalAcked' = (finalAcked \/ isFinal)

\* SaveUnit keeps a newer save. Without the group commit it answers at once.
Receive ==
    /\ inflight # 0 /\ Reach /\ waiting = 0
    /\ regMem' = Max(regMem, inflight)
    /\ memFinal' = IF inflight >= regMem THEN final ELSE memFinal
    \* SaveUnit stores the row's epoch at the time it receives the save.
    /\ memEpoch' = IF inflight >= regMem THEN uepoch ELSE memEpoch
    /\ writer' = IF inflight >= regMem THEN epoch ELSE writer
    /\ inflight' = 0 /\ final' = FALSE
    /\ IF AckAfterCommit
          THEN /\ waiting' = inflight /\ waitFinal' = final
               /\ UNCHANGED << believed, acked, finalAcked >>
          ELSE /\ Answer(inflight, final)
               /\ UNCHANGED << waiting, waitFinal >>
    /\ UNCHANGED << state, sim, regDisk, diskFinal, closed, linkUp, phase, manifest, cnt >>
    /\ UNCHANGED << uepoch, sentEpoch, diskEpoch >>
    /\ UNCHANGED << epoch, resumed, stale, diskWriter >>

\* A flush commits registry.db; the saves that waited for it are answered (CommitUnitSave).
Flush ==
    /\ regDisk' = regMem /\ diskFinal' = memFinal /\ diskEpoch' = memEpoch /\ diskWriter' = writer
    /\ IF waiting # 0 /\ Reach
          THEN Answer(waiting, waitFinal) /\ waiting' = 0 /\ waitFinal' = FALSE
          ELSE UNCHANGED << believed, acked, finalAcked, waiting, waitFinal >>
    /\ UNCHANGED << state, sim, inflight, final, regMem, memFinal, closed, linkUp, phase, manifest, cnt >>
    /\ UNCHANGED << uepoch, sentEpoch, memEpoch >>
    /\ UNCHANGED << epoch, resumed, stale, writer >>

\* The Registry process dies and restarts on registry.db; open requests fail and are sent again.
RegistryCrash ==
    /\ cnt.crash < MaxCrashes
    /\ regMem' = regDisk /\ memFinal' = diskFinal /\ memEpoch' = diskEpoch /\ writer' = diskWriter
    /\ inflight' = 0 /\ final' = FALSE /\ waiting' = 0 /\ waitFinal' = FALSE
    /\ cnt' = [cnt EXCEPT !.crash = @ + 1]
    /\ UNCHANGED << state, sim, believed, regDisk, diskFinal, acked, finalAcked, closed, linkUp,
                    phase, manifest, uepoch, sentEpoch, diskEpoch >>
    /\ UNCHANGED << epoch, resumed, stale, diskWriter >>

\* SE-3453: a Gateway that closes its listener answers the open requests itself, with an empty 200. The
\* owner took it for a stored save, and the request may never have run. FALSE since the fix: it is no
\* answer, and the owner sends the save again, as after RegistryCrash.
EmptyAnswerCounts == FALSE
ClosingAnswer ==
    /\ EmptyAnswerCounts /\ inflight # 0 /\ Reach
    /\ Answer(inflight, final) /\ inflight' = 0 /\ final' = FALSE
    /\ UNCHANGED << state, sim, waiting, waitFinal, regMem, memFinal, regDisk, diskFinal, closed,
                    linkUp, phase, manifest, cnt >>
    /\ UNCHANGED ev

\* The unit goes to a main-host node, which resumes from the Registry's save (ReconcileUnits,
\* ReassignTarget). What the lost owner simulated since is rolled back, by design. The new owner
\* has saved nothing at its epoch, so its first save pass writes the unit (TickUnitSaves).
TakeOver ==
    /\ sim' = "main" /\ state' = regMem /\ believed' = 0
    /\ inflight' = 0 /\ final' = FALSE /\ waiting' = 0 /\ waitFinal' = FALSE
    /\ finalAcked' = FALSE /\ closed' = FALSE
    /\ epoch' = epoch + 1 /\ resumed' = regMem /\ stale' = state
    /\ UNCHANGED << uepoch, sentEpoch, memEpoch, diskEpoch, writer, diskWriter >>

NodeLoss ==
    /\ sim # "none" /\ phase = "run" /\ cnt.loss < MaxLosses
    /\ TakeOver
    /\ cnt' = [cnt EXCEPT !.loss = @ + 1]
    /\ UNCHANGED << regMem, memFinal, regDisk, diskFinal, acked, linkUp, phase, manifest >>

Cut ==
    /\ linkUp /\ sim = "region" /\ cnt.cut < MaxCuts
    /\ linkUp' = FALSE
    /\ cnt' = [cnt EXCEPT !.cut = @ + 1]
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    regDisk, diskFinal, acked, finalAcked, closed, phase, manifest >>
    /\ UNCHANGED ev

\* The link is back inside the window: nothing was lost.
Return ==
    /\ ~linkUp /\ linkUp' = TRUE
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    regDisk, diskFinal, acked, finalAcked, closed, phase, manifest, cnt >>
    /\ UNCHANGED ev

\* The window runs out: the region node is declared dead and a main-host node takes the unit.
Expire ==
    /\ ~linkUp /\ sim = "region" /\ phase = "run"
    /\ TakeOver
    /\ UNCHANGED << regMem, memFinal, regDisk, diskFinal, acked, linkUp, phase, manifest, cnt >>

Stop ==
    /\ phase = "run" /\ phase' = "stopping"
    \* Saves written before the stop began are not final saves of it.
    /\ memFinal' = FALSE
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, regMem, regDisk,
                    diskFinal, acked, finalAcked, closed, linkUp, manifest, cnt >>
    /\ UNCHANGED ev

\* CompleteShutdown: with FinalSaves it waits for the final save at the row's epoch (dirty "unit:N"
\* otherwise; the owner's Empty report is refused until then, UnitsHoldingEmpty), commits, and records
\* the manifest. The owner then exits.
Complete ==
    /\ phase = "stopping"
    /\ FinalSaves => (memFinal /\ memEpoch = uepoch)
    /\ phase' = "down" /\ sim' = "none"
    /\ regDisk' = regMem /\ diskFinal' = memFinal /\ manifest' = regMem /\ diskEpoch' = memEpoch
    /\ diskWriter' = writer
    /\ UNCHANGED << state, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    acked, finalAcked, closed, linkUp, cnt >>
    /\ UNCHANGED << uepoch, sentEpoch, memEpoch >>
    /\ UNCHANGED << epoch, resumed, stale, writer >>

\* SE-2943: the unit was in a grant out of its owner when the stop began, and the grant's target is
\* lost (ReconcileUnits): the row goes back to the owner at a new epoch. No node simulated the unit
\* since, so the owner's state is still the unit's state.
GrantLost ==
    /\ phase = "stopping" /\ sim # "none" /\ cnt.ret < MaxReturns
    /\ uepoch' = uepoch + 1
    /\ cnt' = [cnt EXCEPT !.ret = @ + 1]
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    regDisk, diskFinal, acked, finalAcked, closed, linkUp, phase, manifest >>
    /\ UNCHANGED << sentEpoch, memEpoch, diskEpoch >>
    /\ UNCHANGED fv

\* The lost owner's late save reaches SaveUnit. Fenced, it is refused (its process epoch is lost,
\* and it is neither the owner nor the owner before the last flip). Unfenced, a newer stamp is kept.
StaleReceive ==
    /\ stale # 0 /\ stale' = 0
    /\ IF ~Fenced /\ stale > regMem
          THEN regMem' = stale /\ memFinal' = FALSE /\ writer' = epoch - 1
          ELSE UNCHANGED << regMem, memFinal, writer >>
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, regDisk, diskFinal,
                    acked, finalAcked, closed, linkUp, phase, manifest, cnt >>
    /\ UNCHANGED << uepoch, sentEpoch, memEpoch, diskEpoch, epoch, resumed, diskWriter >>

\* A delayed unload used to capture the already closed grids and commit an empty save.
\* Collapse its send, receive and durable commit into one step. Zero denotes no grids.
AllowLatePark == FALSE
LatePark ==
    /\ AllowLatePark /\ phase = "stopping" /\ closed /\ finalAcked /\ Reach
    /\ regMem' = 0 /\ regDisk' = 0
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, memFinal,
                    diskFinal, acked, finalAcked, closed, linkUp, phase, manifest, cnt, ev >>

Next ==
    \/ LatePark
    \/ Tick \/ Send \/ Receive \/ Flush \/ RegistryCrash \/ ClosingAnswer
    \/ NodeLoss \/ Cut \/ Return \/ Expire \/ Stop \/ Complete \/ GrantLost \/ StaleReceive

Spec == Init /\ [][Next]_vars

\* For StopCompletes: the owner keeps sending, the Registry keeps receiving and committing, and the
\* stop completes once it may.
FairSpec == Spec /\ WF_vars(Send) /\ WF_vars(Receive) /\ WF_vars(Flush) /\ WF_vars(Complete)

-----------------------------------------------------------------------------
\* No answered save is lost: the Registry (after any crash) and the unit's next owner hold at
\* least every version the owner was told is saved. Without it a crash leaves the owner believing
\* a save the Registry lost, and it does not save the unit again until it changes.
NoAckedLoss == acked <= regMem /\ believed <= regMem

\* SaveCatalog's FencedWrites for units: a save a lost owner wrote is never newer than the state the
\* current owner resumed from. Without it the Registry keeps a state from a timeline that was rolled
\* back, and the new owner's saves of its own, older-stamped states are refused.
FencedWrites == writer < epoch => regMem <= resumed

\* A clean stop loses nothing: registry.db and the manifest hold the state the unit stopped in.
CleanStopLosesNothing == phase = "down" => (regDisk = state /\ manifest = state)

\* SE-2943: a stop completes clean, also when a grant out of the owner lost its target meanwhile. Before
\* the fix the owner's final state, answered at the old epoch, was never sent again: the Registry
\* refused its Empty report until the drain deadline killed it, and the stop ended dirty.
StopCompletes == (phase = "stopping") ~> (phase = "down")
=============================================================================
