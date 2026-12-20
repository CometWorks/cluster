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
    CloseAtFinal     \* TRUE: the owner closes the unit's grids when it takes the final state.
                     \* FALSE: it simulates on until it exits.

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
    cnt         \* budgets used

vars == << state, sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
           regDisk, diskFinal, acked, finalAcked, closed, linkUp, phase, manifest, cnt >>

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

Init ==
    /\ state = 1 /\ sim = "region" /\ believed = 1
    /\ inflight = 0 /\ final = FALSE /\ waiting = 0 /\ waitFinal = FALSE
    /\ regMem = 1 /\ memFinal = FALSE /\ regDisk = 1 /\ diskFinal = FALSE
    /\ acked = 1 /\ finalAcked = FALSE /\ closed = FALSE /\ linkUp = TRUE /\ phase = "run" /\ manifest = 0
    /\ cnt = [crash |-> 0, loss |-> 0, cut |-> 0]

\* The world simulates the unit until its owner closed it for the final save.
Tick ==
    /\ sim # "none" /\ state < MaxTicks /\ ~closed
    /\ state' = state + 1
    /\ UNCHANGED << sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    regDisk, diskFinal, acked, finalAcked, closed, linkUp, phase, manifest, cnt >>

\* TickUnitSaves saves a unit that changed since its last answered save. A Closed node takes the final
\* state of every unit it simulates, closes its grids and sends that state until it is answered
\* (GhostGrids.Final.cs).
Send ==
    /\ sim # "none" /\ inflight = 0 /\ Reach
    /\ \/ state > believed
       \/ FinalSaves /\ phase = "stopping" /\ ~finalAcked
    /\ inflight' = state
    /\ final' = (FinalSaves /\ phase = "stopping")
    /\ closed' = (closed \/ (CloseAtFinal /\ FinalSaves /\ phase = "stopping"))
    /\ UNCHANGED << state, sim, believed, waiting, waitFinal, regMem, memFinal, regDisk,
                    diskFinal, acked, finalAcked, linkUp, phase, manifest, cnt >>

Answer(v, isFinal) ==
    /\ believed' = Max(believed, v)
    /\ acked' = Max(acked, v)
    /\ finalAcked' = (finalAcked \/ isFinal)

\* SaveUnit keeps a newer save. Without the group commit it answers at once.
Receive ==
    /\ inflight # 0 /\ Reach /\ waiting = 0
    /\ regMem' = Max(regMem, inflight)
    /\ memFinal' = IF inflight >= regMem THEN final ELSE memFinal
    /\ inflight' = 0 /\ final' = FALSE
    /\ IF AckAfterCommit
          THEN /\ waiting' = inflight /\ waitFinal' = final
               /\ UNCHANGED << believed, acked, finalAcked >>
          ELSE /\ Answer(inflight, final)
               /\ UNCHANGED << waiting, waitFinal >>
    /\ UNCHANGED << state, sim, regDisk, diskFinal, closed, linkUp, phase, manifest, cnt >>

\* A flush commits registry.db; the saves that waited for it are answered (CommitUnitSave).
Flush ==
    /\ regDisk' = regMem /\ diskFinal' = memFinal
    /\ IF waiting # 0 /\ Reach
          THEN Answer(waiting, waitFinal) /\ waiting' = 0 /\ waitFinal' = FALSE
          ELSE UNCHANGED << believed, acked, finalAcked, waiting, waitFinal >>
    /\ UNCHANGED << state, sim, inflight, final, regMem, memFinal, closed, linkUp, phase, manifest, cnt >>

\* The Registry process dies and restarts on registry.db; open requests fail and are sent again.
RegistryCrash ==
    /\ cnt.crash < MaxCrashes
    /\ regMem' = regDisk /\ memFinal' = diskFinal
    /\ inflight' = 0 /\ final' = FALSE /\ waiting' = 0 /\ waitFinal' = FALSE
    /\ cnt' = [cnt EXCEPT !.crash = @ + 1]
    /\ UNCHANGED << state, sim, believed, regDisk, diskFinal, acked, finalAcked, closed, linkUp,
                    phase, manifest >>

\* The unit goes to a main-host node, which resumes from the Registry's save (ReconcileUnits,
\* ReassignTarget). What the lost owner simulated since is rolled back, by design. The new owner
\* has saved nothing at its epoch, so its first save pass writes the unit (TickUnitSaves).
TakeOver ==
    /\ sim' = "main" /\ state' = regMem /\ believed' = 0
    /\ inflight' = 0 /\ final' = FALSE /\ waiting' = 0 /\ waitFinal' = FALSE
    /\ finalAcked' = FALSE /\ closed' = FALSE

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

\* The link is back inside the window: nothing was lost.
Return ==
    /\ ~linkUp /\ linkUp' = TRUE
    /\ UNCHANGED << state, sim, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    regDisk, diskFinal, acked, finalAcked, closed, phase, manifest, cnt >>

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

\* CompleteShutdown: with FinalSaves it waits for the final save (dirty "unit:N" otherwise),
\* commits, and records the manifest. The owner then exits.
Complete ==
    /\ phase = "stopping"
    /\ FinalSaves => memFinal
    /\ phase' = "down" /\ sim' = "none"
    /\ regDisk' = regMem /\ diskFinal' = memFinal /\ manifest' = regMem
    /\ UNCHANGED << state, believed, inflight, final, waiting, waitFinal, regMem, memFinal,
                    acked, finalAcked, closed, linkUp, cnt >>

Next ==
    \/ Tick \/ Send \/ Receive \/ Flush \/ RegistryCrash
    \/ NodeLoss \/ Cut \/ Return \/ Expire \/ Stop \/ Complete

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
\* No answered save is lost: the Registry (after any crash) and the unit's next owner hold at
\* least every version the owner was told is saved. Without it a crash leaves the owner believing
\* a save the Registry lost, and it does not save the unit again until it changes.
NoAckedLoss == acked <= regMem /\ believed <= regMem

\* A clean stop loses nothing: registry.db and the manifest hold the state the unit stopped in.
CleanStopLosesNothing == phase = "down" => (regDisk = state /\ manifest = state)
=============================================================================
