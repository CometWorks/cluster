---------------------------- MODULE NodeLifecycle ----------------------------
(***************************************************************************)
(* The lifecycle of the cluster's regular nodes as the Registry and the    *)
(* node process each see it: registration and epochs, the two heartbeats,  *)
(* the node lease, lease expiry, fencing of a node the Registry gave up    *)
(* on, close and drain, and the slot's respawn. One unit row stands for    *)
(* everything a node owns: it lives on its owner node's lease, the sweep   *)
(* reassigns it, and a Closed node final-saves it.                         *)
(*                                                                         *)
(* README.md in this folder maps every variable and action to the design   *)
(* documents and to the code, and lists what is left out.                  *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Nodes,              \* node slots (model values); a slot's node id is reused, its epoch is not
    TTL,                \* lease time to live, in clock ticks (one tick = one heartbeat period)
    MaxCrashes,         \* node process crashes in one behavior
    MaxFaults,          \* process freezes, stuck heartbeat loops and game-thread stalls
    MaxStallKills,      \* nodes the Registry declares Dead while they still heartbeat (stall kill)
    MaxCuts,            \* cuts of a node's link to the Gateway
    MaxGatewayCrashes,  \* Gateway (Registry) process crashes
    MaxSpawnFails,      \* spawns that fail before the node registers
    MaxCloses,          \* nodes closed by a rotation, a drain or an operator
    MaxStalls,          \* long passes that hold the Registry's lock (SE-2298)
    MaxUnitEpoch,       \* state constraint: the unit epoch stays at or below this
    ReassignActive,     \* SE-2943: ReassignTarget picks among Active regular nodes only. FALSE:
                        \* the owner before the last flip first if it is not lost, Closed included
    EmptyHolds,         \* Proposed (SE-2943): a node holds its simulation once it posted Empty, as
                        \* a fenced one does. FALSE: only the lease and a 409 hold it
    EmptyWaitsResume    \* SE-2943 (U-F1): the Registry refuses Empty (503, not yet) while the node
                        \* owns the unit at the row's epoch and has not saved it, and the final pass
                        \* waits for a resume in progress. FALSE: Empty while the resume runs

ASSUME /\ TTL \in Nat /\ TTL >= 2
       /\ MaxCrashes \in Nat /\ MaxFaults \in Nat /\ MaxStallKills \in Nat /\ MaxCuts \in Nat
       /\ MaxGatewayCrashes \in Nat /\ MaxSpawnFails \in Nat /\ MaxCloses \in Nat
       /\ MaxStalls \in Nat
       /\ MaxUnitEpoch \in Nat
       /\ ReassignActive \in BOOLEAN /\ EmptyHolds \in BOOLEAN /\ EmptyWaitsResume \in BOOLEAN

VARIABLES
    rnode,      \* Registry: node -> its row: epoch, state and the age of its lease
    urow,       \* Registry: the unit row: owner node, owner's node epoch, unit epoch
    gwUp,       \* the Gateway process (and with it the Registry) is up
    stall,      \* 0: the Registry answers; k > 0: a long pass holds its lock, for k - 1 ticks now
    backoff,    \* executor: node -> the slot waits out a spawn backoff
    proc,       \* node -> state of its process, as the process itself knows it
    epoch,      \* node -> epoch the process registered at, 0 before that
    live,       \* node -> unit epoch of the grids it simulates, 0 if none
    resuming,   \* node -> unit epoch of a resume in progress, 0 if none
    hold,       \* node -> registry hold: no registry request from the game thread
    quiet,      \* node -> ticks since its ownership heartbeat was last answered
    mode,       \* node -> "ok", "frozen" (whole process stopped), "stuck" (ownership heartbeat
                \* loop) or "stalled" (game thread)
    recheck,    \* node -> its game thread ran on after a long stall and no heartbeat answered since
    link,       \* node -> its link to the Gateway is up
    uprev,      \* the unit row's Previous (node, epoch): the owner before the last flip
    held,       \* node -> the unit epoch at which it last held the unit's grids, 0 if none
    crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls  \* budgets used

vars == <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet, mode,
          recheck, link, uprev, held, crashes, faults, stallKills, cuts, gwCrashes, spawnFails,
          closes, stalls>>

RegStates == {"None", "Active", "Closed", "Empty", "Dead"}
\* Exiting: fenced (a 409), exit requested. Leaving: reported Empty, exit requested, not fenced.
ProcStates == {"Down", "Starting", "Up", "Closed", "Exiting", "Leaving"}
Quitting == {"Exiting", "Leaving"}
Registered == {"Up", "Closed"}      \* the process runs its loops
Alive(n) == proc[n] # "Down"

Min(a, b) == IF a < b THEN a ELSE b

\* Ticks without an answered heartbeat after which a node holds at the latest: half the lease the
\* answer named (LeaseSelfFence.HoldDue, SE-2344). A request that times out sets it sooner.
HoldAfter == TTL \div 2

-----------------------------------------------------------------------------
(* Registry reads *)

Leased(n) == rnode[n].state \in {"Active", "Closed"}
Lapsed(n) == Leased(n) /\ rnode[n].age >= TTL

\* RequireNode: the request names the current incarnation.
Current(n, e) == rnode[n].epoch = e /\ rnode[n].state # "None"
\* SE-2343: RequireNode also refuses an incarnation whose lease lapsed and was not swept yet, as
\* it refuses a Dead one. The sweep's own rules decide (a held lease, the start-up hold and a late
\* sweep that will shield the leases do not lapse); here the lease ages only while the Registry
\* runs.
Accepted(n, e) == Current(n, e) /\ ~Lapsed(n)
\* RequireRegularActiveNode
ActiveAt(n, e) == Accepted(n, e) /\ rnode[n].state = "Active"

OwnedBy(n, e) == urow.node = n /\ urow.epoch = e
OwnedAt(n, e, u) == OwnedBy(n, e) /\ urow.uepoch = u

\* The Registry answers requests: its process is up and no long pass holds its lock.
Serving == gwUp /\ stall = 0

\* The node can reach the Registry.
Reach(n) == link[n] /\ Serving

\* UnitNodeLost: the node's row is at another epoch, Dead or Empty. rn is a map of node rows, so
\* that the sweep can ask after its own verdicts.
UnitLostIn(rn, n, e) == rn[n].epoch # e \/ rn[n].state \in {"None", "Dead", "Empty"}
UnitOwnerLostIn(rn) == UnitLostIn(rn, urow.node, urow.epoch)
UnitOwnerLost == UnitOwnerLostIn(rnode)
\* ReassignTarget, asked inside the sweep after it declared the lapsed nodes Dead. With
\* ReassignActive the candidates are the Active nodes; which of them comes first (the previous owner,
\* the region, a host with a save copy, the fewest units) is a choice here. Without it the owner before
\* the last flip comes first whenever it is not lost, Closed included.
\* One sweep may see a node still Active while the scale-in is draining it.
\* UnitsRetiring holds that snapshot fixed, excluding the node even as a regional fallback.
Retiring == {}
ActiveIn(rn) == {n \in Nodes \ Retiring : rn[n].state = "Active" /\ rn[n].age < TTL}
PrevOkIn(rn) == /\ rn[uprev.node].epoch = uprev.epoch /\ rn[uprev.node].age < TTL
                /\ rn[uprev.node].state \in {"Active", "Closed"}
CandidatesIn(rn) == IF ~ReassignActive /\ PrevOkIn(rn) THEN {uprev.node} ELSE ActiveIn(rn)
\* ReconcileUnits: a lost owner's unit goes to a candidate at the next unit epoch, in the same
\* pass. Without a candidate the row stays until a sweep finds one.
ReconcileUnits(rn) ==
    IF UnitOwnerLostIn(rn) /\ CandidatesIn(rn) # {}
       THEN \E t \in CandidatesIn(rn) :
                urow' = [node |-> t, epoch |-> rn[t].epoch, uepoch |-> urow.uepoch + 1]
       ELSE urow' = urow

-----------------------------------------------------------------------------
(* Node reads *)

\* SE-2340 (F1): the node holds its simulation once its ownership heartbeat went unanswered for one
\* tick less than the lease the answer named (LeaseSelfFence), after a game-thread stall until a
\* heartbeat sent after it is answered, and from a 409 until it exits. Checked on every frame.
\* A node that reported Empty (Leaving) holds only with EmptyHolds; in the code its lease does,
\* TTL - 1 after its last answered heartbeat, since its ownership heartbeat loop has ended.
SelfFenced(n) == \/ quiet[n] >= TTL - 1 \/ recheck[n] \/ proc[n] = "Exiting"
                 \/ proc[n] = "Leaving" /\ EmptyHolds

\* The node simulates the unit's grids.
Simulating(n) == Alive(n) /\ mode[n] \notin {"frozen", "stalled"} /\ live[n] > 0 /\ ~SelfFenced(n)

\* What a crash or an exit leaves of the process.
Stopped(n) ==
    /\ proc' = [proc EXCEPT ![n] = "Down"]
    /\ epoch' = [epoch EXCEPT ![n] = 0]
    /\ live' = [live EXCEPT ![n] = 0]
    /\ resuming' = [resuming EXCEPT ![n] = 0]
    /\ hold' = [hold EXCEPT ![n] = FALSE]
    /\ quiet' = [quiet EXCEPT ![n] = 0]
    /\ mode' = [mode EXCEPT ![n] = "ok"]
    /\ recheck' = [recheck EXCEPT ![n] = FALSE]
    /\ held' = [held EXCEPT ![n] = 0]

Budgets == <<crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

-----------------------------------------------------------------------------
(* The clock *)

\* The ownership heartbeat loop runs (it has its own thread, so a stalled game thread does not
\* stop it).
Beating == {"ok", "stalled"}

\* A node whose loops run and reach the Registry has both heartbeats answered in every period. One
\* that does not reach it holds once HoldAfter periods went unanswered.
Punctual(n) ==
    /\ (proc[n] \in Registered /\ mode[n] \in Beating /\ Reach(n)) => quiet[n] = 0
    /\ (proc[n] \in Registered /\ mode[n] # "frozen" /\ Reach(n) /\ Current(n, epoch[n])
            /\ Leased(n)) => rnode[n].age = 0
    /\ (proc[n] \in Registered /\ mode[n] \in Beating /\ ~Reach(n))
            => (quiet[n] < HoldAfter \/ hold[n])

\* One heartbeat period passes. The Registry's leases age only while it runs: a restarted Registry
\* shields every lease for one TTL (GatewayStart). They age while a long pass holds the lock, too.
\* The unit has no lease of its own: it lives on its owner node's lease.
Tick ==
    /\ \A n \in Nodes : Punctual(n)
    /\ quiet' = [n \in Nodes |-> IF proc[n] \in Registered \cup Quitting
                                    THEN Min(TTL, quiet[n] + 1) ELSE quiet[n]]
    /\ rnode' = IF gwUp
                   THEN [n \in Nodes |->
                            IF Leased(n) THEN [rnode[n] EXCEPT !.age = Min(TTL, @ + 1)]
                            ELSE rnode[n]]
                   ELSE rnode
    /\ stall' = IF stall > 0 THEN Min(TTL + 1, stall + 1) ELSE 0
    /\ UNCHANGED <<urow, gwUp, backoff, proc, epoch, live, resuming, hold, mode, recheck, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* Spawn, registration and exit *)

\* The executor starts the slot's process.
Spawn(n) ==
    /\ proc[n] = "Down" /\ ~backoff[n]
    /\ proc' = [proc EXCEPT ![n] = "Starting"]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, epoch, live, resuming, hold, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED Budgets

\* The process dies or gives up before it registered (join timeout, rejection, bad host).
SpawnFail(n) ==
    /\ proc[n] = "Starting"
    /\ spawnFails < MaxSpawnFails
    /\ spawnFails' = spawnFails + 1
    /\ proc' = [proc EXCEPT ![n] = "Down"]
    /\ backoff' = [backoff EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, gwCrashes, closes, stalls>>

BackoffElapsed(n) ==
    /\ backoff[n]
    /\ backoff' = [backoff EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, proc, epoch, live, resuming, hold, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED Budgets

\* RegisterNode: a new incarnation replaces the slot's row, whatever its state, at the next epoch.
\* The unit row of the old incarnation names a lost owner from here on; the next sweep reassigns it.
Register(n) ==
    /\ proc[n] = "Starting" /\ Reach(n)
    /\ rnode' = [rnode EXCEPT ![n] = [epoch |-> @.epoch + 1, state |-> "Active", age |-> 0]]
    /\ epoch' = [epoch EXCEPT ![n] = rnode[n].epoch + 1]
    /\ proc' = [proc EXCEPT ![n] = "Up"]
    /\ UNCHANGED <<urow, gwUp, stall, backoff, live, resuming, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* The process leaves by itself: a fenced node discards what it holds without saving, an Empty
\* node has nothing left. The exit watchdog bounds both.
Exit(n) ==
    /\ proc[n] \in Quitting /\ mode[n] # "frozen"
    /\ Stopped(n)
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, link>>
    /\ UNCHANGED Budgets

\* The executor kills the process of an incarnation the Registry has as Dead or Empty. An Empty one
\* only when its slot had the drain planned (a rotation, a stop): MarkEmpty plans no kill for a node
\* the Registry closed by itself (a save failure, a stall), which has to exit alone (ClosedUnplanned).
ClosedUnplanned == FALSE
Kill(n) ==
    /\ Alive(n) /\ Reach(n)
    /\ Current(n, epoch[n])
    /\ rnode[n].state = "Dead" \/ (rnode[n].state = "Empty" /\ ~ClosedUnplanned)
    /\ Stopped(n)
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* Heartbeats *)

\* What a heartbeat answered with 409 does: the incarnation is fenced, it discards and exits.
Refused(n) == ~Accepted(n, epoch[n]) \/ rnode[n].state = "Dead"

\* SE-3181: a closing node whose heartbeat is answered Empty exits as after the answer to its report
\* (EmptyReport). Only MarkEmpty and MarkEmptyLost make a row Empty, so the node has sent one.
EmptyHeard == TRUE

\* The ownership heartbeat (RegistryLoop): renews the node lease. Its answer releases the hold,
\* tells the node that it is Closed, and names the owner of the unit at the unit epoch. The owner
\* resumes a unit it does not hold (resuming stands for the resume in progress); a node that is not
\* the owner closes its grids and drops its resume (GhostGrids.ReconcileUnit). SE-2939's HeldGuard:
\* never again at a unit epoch whose grids the node held (held).
PBeat(n) ==
    /\ proc[n] \in Registered /\ mode[n] \in Beating /\ Reach(n)
    /\ IF Refused(n)
          THEN /\ proc' = [proc EXCEPT ![n] = "Exiting"]
               /\ UNCHANGED <<rnode, live, resuming, hold, quiet, recheck>>
          ELSE LET mine == OwnedBy(n, epoch[n])
                   start == mine /\ live[n] # urow.uepoch /\ held[n] # urow.uepoch
                   keep == mine /\ urow.uepoch = resuming[n]
               IN  /\ rnode' = [rnode EXCEPT ![n].age = 0]
                   /\ live' = [live EXCEPT ![n] = IF mine THEN @ ELSE 0]
                   /\ resuming' = [resuming EXCEPT ![n] = IF start THEN urow.uepoch
                                                          ELSE IF keep THEN @ ELSE 0]
                   /\ hold' = [hold EXCEPT ![n] = FALSE]
                   /\ quiet' = [quiet EXCEPT ![n] = 0]
                   /\ recheck' = [recheck EXCEPT ![n] = FALSE]
                   /\ proc' = [proc EXCEPT ![n] =
                                    IF rnode[n].state = "Closed" THEN "Closed"
                                    ELSE IF rnode[n].state = "Empty" /\ EmptyHeard THEN "Leaving"
                                    ELSE @]
    /\ UNCHANGED <<urow, gwUp, stall, backoff, epoch, mode, link>>
    /\ UNCHANGED Budgets

\* The liveness heartbeat (RegistrationHeartbeat): its own thread and message, no ownership report.
\* It renews the node lease only.
LBeat(n) ==
    /\ proc[n] \in Registered /\ mode[n] # "frozen" /\ Reach(n)
    /\ IF Refused(n)
          THEN /\ proc' = [proc EXCEPT ![n] = "Exiting"]
               /\ UNCHANGED rnode
          ELSE /\ rnode' = [rnode EXCEPT ![n].age = 0]
               /\ UNCHANGED proc
    /\ UNCHANGED <<urow, gwUp, stall, backoff, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED Budgets

\* A registry request got no answer: the node holds (NoteRegistryReachable).
BeatTimeout(n) ==
    /\ proc[n] \in Registered /\ mode[n] \in Beating /\ ~Reach(n)
    /\ ~hold[n]
    /\ hold' = [hold EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED Budgets

\* SE-3452: a Gateway that exits closes its listener, which answers a request on an open connection
\* with a 404 of its own. The node took it for a refusal. TRUE: before the fix. Since then it is no
\* answer, as in BeatTimeout.
ClosingFences == FALSE
ClosingAnswer(n) ==
    /\ ClosingFences
    /\ proc[n] \in Registered /\ mode[n] # "frozen" /\ link[n] /\ ~gwUp
    /\ proc' = [proc EXCEPT ![n] = "Exiting"]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, epoch, live, resuming, hold, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* The Registry's sweep and its other verdicts *)

\* ExpireLeases, one pass under the lock: every node whose lease lapsed is Dead, and ReconcileUnits
\* at the end of the same pass reassigns a lost owner's unit, a Dead owner's as well as an Empty or
\* restarted one's. It runs in every pass, so the sweep is enabled when it would act.
Sweep ==
    LET dead == {n \in Nodes : Lapsed(n)}
        rn == [n \in Nodes |-> IF n \in dead THEN [rnode[n] EXCEPT !.state = "Dead"] ELSE rnode[n]]
    IN  /\ Serving
        /\ dead # {} \/ (UnitOwnerLostIn(rn) /\ CandidatesIn(rn) # {})
        /\ rnode' = rn
        /\ ReconcileUnits(rn)
        /\ UNCHANGED <<gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet, mode,
                       recheck, link>>
        /\ UNCHANGED Budgets

\* The stall kill of ExpireLeases: the node heartbeats, its simulation frame has not moved for
\* SimulationStallKill. Dead with a fresh lease, and its unit reassigned in the same pass. The node
\* may run on. The Registry sees no frame move while the game thread stalls, until a heartbeat
\* after the stall reports one (recheck), and while the ownership heartbeat, which carries the
\* frame, is silent.
StallKill(n) ==
    /\ Serving /\ Leased(n)
    /\ mode[n] = "stalled" \/ recheck[n] \/ quiet[n] >= TTL
    /\ stallKills < MaxStallKills
    /\ stallKills' = stallKills + 1
    /\ rnode' = [rnode EXCEPT ![n].state = "Dead"]
    /\ ReconcileUnits(rnode')
    /\ UNCHANGED <<gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED <<crashes, faults, cuts, gwCrashes, spawnFails, closes, stalls>>

\* CloseNode, and every other way to Closed: rotation, scale-in, a reported save failure, the
\* stall drain.
CloseNode(n) ==
    /\ Serving /\ rnode[n].state = "Active" /\ ~Lapsed(n)
    /\ closes < MaxCloses
    /\ closes' = closes + 1
    /\ rnode' = [rnode EXCEPT ![n].state = "Closed"]
    /\ UNCHANGED <<urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, gwCrashes, spawnFails, stalls>>

-----------------------------------------------------------------------------
(* The unit on the node: resume, final save, Empty *)

\* The resume (GhostGrids.Resume) builds the grids when the unit's save arrives. It runs on its
\* own, also on a node that has reported Empty meanwhile: the final pass skips a unit with no grids
\* yet.
UnitResumed(n) ==
    /\ proc[n] \in Registered \cup {"Leaving"}
    /\ mode[n] = "ok"
    /\ resuming[n] > 0
    /\ live' = [live EXCEPT ![n] = resuming[n]]
    /\ resuming' = [resuming EXCEPT ![n] = 0]
    /\ held' = [held EXCEPT ![n] = resuming[n]]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED Budgets

\* GhostGrids.FinalPass: a Closed node takes the final state of a unit it simulates, closes its
\* grids and writes the save. The pass repeats while a save is out, so it may come at any time.
FinalSaveUnit(n) ==
    /\ proc[n] = "Closed" /\ mode[n] = "ok"
    /\ live[n] > 0
    /\ live' = [live EXCEPT ![n] = 0]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, resuming, hold, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED Budgets

\* MarkEmpty, posted by the ownership heartbeat loop of a Closed node once its final pass took every
\* simulated unit; the next sweep reassigns them. Without EmptyWaitsResume it posts whether or not
\* a resume is still in progress, and the Registry does not ask about units. With it the pass
\* waits for the resume, and the Registry answers "not yet" (503: no change, no fence) while the
\* node owns the unit at the row's epoch without having held its grids there: the final save of
\* that epoch is not in. A refusal (409: not Closed, another epoch, lapsed) fences the node. An
\* accepted report ends the ownership heartbeat loop and requests the exit, without a fence. Each
\* report follows a heartbeat answered Closed, so a node whose row is Empty already sends none.
MarkEmpty(n) ==
    /\ proc[n] = "Closed" /\ mode[n] = "ok" /\ Reach(n)
    /\ ~(Current(n, epoch[n]) /\ rnode[n].state = "Empty")
    /\ live[n] = 0 /\ (~EmptyWaitsResume \/ resuming[n] = 0)
    /\ ~(EmptyWaitsResume /\ Accepted(n, epoch[n]) /\ OwnedBy(n, epoch[n])
         /\ held[n] # urow.uepoch)
    /\ LET ok == Accepted(n, epoch[n]) /\ rnode[n].state = "Closed"
       IN  /\ rnode' = IF ok THEN [rnode EXCEPT ![n].state = "Empty"] ELSE rnode
           /\ proc' = [proc EXCEPT ![n] = IF ok THEN "Leaving" ELSE "Exiting"]
    /\ UNCHANGED <<urow, gwUp, stall, backoff, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED Budgets

\* The Registry takes the report and the answer is lost (the request timed out): the row is Empty and
\* the node goes on as Closed, holding (SE-3181). A configuration sets LoseAnswers.
LoseAnswers == FALSE
MarkEmptyLost(n) ==
    /\ LoseAnswers
    /\ proc[n] = "Closed" /\ mode[n] = "ok" /\ Reach(n)
    /\ live[n] = 0 /\ (~EmptyWaitsResume \/ resuming[n] = 0)
    /\ ~(EmptyWaitsResume /\ OwnedBy(n, epoch[n]) /\ held[n] # urow.uepoch)
    /\ Accepted(n, epoch[n]) /\ rnode[n].state = "Closed"
    /\ rnode' = [rnode EXCEPT ![n].state = "Empty"]
    /\ hold' = [hold EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<urow, gwUp, stall, backoff, proc, epoch, live, resuming, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* Failures *)

Crash(n) ==
    /\ Alive(n)
    /\ crashes < MaxCrashes
    /\ crashes' = crashes + 1
    /\ Stopped(n)
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, link>>
    /\ UNCHANGED <<faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The whole process stops running (SIGSTOP, a long pause, a livelock) and later runs on where it
\* was: no heartbeat, no simulation, and it notices nothing.
Freeze(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ faults < MaxFaults
    /\ faults' = faults + 1
    /\ mode' = [mode EXCEPT ![n] = "frozen"]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet,
                   recheck, link>>
    /\ UNCHANGED <<crashes, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The ownership heartbeat loop is stuck in a slow call. The liveness heartbeat and the game run on.
BeatStick(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ faults < MaxFaults
    /\ faults' = faults + 1
    /\ mode' = [mode EXCEPT ![n] = "stuck"]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet,
                   recheck, link>>
    /\ UNCHANGED <<crashes, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The game thread stops in one long call (a slow load, a livelock); the heartbeat threads run on
\* and report the same frame, which the Registry reads as a simulation stall (StallKill).
GameStall(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ faults < MaxFaults
    /\ faults' = faults + 1
    /\ mode' = [mode EXCEPT ![n] = "stalled"]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet,
                   recheck, link>>
    /\ UNCHANGED <<crashes, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The process or its stuck thread runs on. After a game-thread stall the node holds its simulation
\* until a heartbeat sent after it is answered (LeaseSelfFence.Frame): the Registry may have
\* stall-killed it meanwhile. A frozen process needs no such step: its heartbeats stopped too, and
\* quiet covers it.
RunOn(n) ==
    /\ mode[n] # "ok"
    /\ mode' = [mode EXCEPT ![n] = "ok"]
    /\ recheck' = [recheck EXCEPT ![n] = IF mode[n] = "stalled" THEN TRUE ELSE @]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet,
                   link>>
    /\ UNCHANGED Budgets

LinkCut(n) ==
    /\ link[n]
    /\ cuts < MaxCuts
    /\ cuts' = cuts + 1
    /\ link' = [link EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet,
                   mode, recheck>>
    /\ UNCHANGED <<crashes, faults, stallKills, gwCrashes, spawnFails, closes, stalls>>

LinkRestore(n) ==
    /\ ~link[n]
    /\ link' = [link EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<rnode, urow, gwUp, stall, backoff, proc, epoch, live, resuming, hold, quiet,
                   mode, recheck>>
    /\ UNCHANGED Budgets

\* The Gateway process stops: a crash, a restart, or a Gateway swap onto another build (SE-2104),
\* which exits on purpose and is started again within seconds.
GatewayCrash ==
    /\ gwUp
    /\ gwCrashes < MaxGatewayCrashes
    /\ gwCrashes' = gwCrashes + 1
    /\ gwUp' = FALSE
    /\ stall' = 0
    /\ UNCHANGED <<rnode, urow, backoff, proc, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, spawnFails, closes, stalls>>

\* The Registry comes back with its rows and expires nothing for one TTL (_expiryHoldUntil): every
\* lease starts over.
GatewayStart ==
    /\ ~gwUp
    /\ gwUp' = TRUE
    /\ rnode' = [n \in Nodes |-> [rnode[n] EXCEPT !.age = 0]]
    /\ UNCHANGED <<urow, stall, backoff, proc, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED Budgets

\* A long pass takes the Registry's lock (PlanRetention bringing archived saves back after a
\* restore, SE-2298): no request is answered and the sweep waits, while the clock runs on. It
\* starts right after a sweep, so no lease has lapsed yet.
RegistryStall ==
    /\ Serving
    /\ stalls < MaxStalls
    /\ \A n \in Nodes : ~Lapsed(n)
    /\ stalls' = stalls + 1
    /\ stall' = 1
    /\ UNCHANGED <<rnode, urow, gwUp, backoff, proc, epoch, live, resuming, hold, quiet, mode,
                   recheck, link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes>>

\* The pass lets go of the lock. Once the pass held it for half a TTL or more, the late sweep
\* (ExpireLeases, StallShield.cs, SE-2298) first gives every lease one TTL, as GatewayStart does, so
\* it cannot declare Dead a node whose heartbeat waited behind the pass.
RegistryStallEnd ==
    /\ gwUp /\ stall > 0
    /\ stall' = 0
    /\ rnode' = IF stall - 1 >= TTL \div 2
                   THEN [n \in Nodes |-> IF Leased(n) THEN [rnode[n] EXCEPT !.age = 0]
                                         ELSE rnode[n]]
                   ELSE rnode
    /\ UNCHANGED <<urow, gwUp, backoff, proc, epoch, live, resuming, hold, quiet, mode, recheck,
                   link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------

\* A serving cluster: every node registered at epoch 1, one of them owns the unit at unit epoch 1.
\* The unit may have come to its owner by a flip from any node (its Previous), at epoch 1 too.
Init ==
    \E o \in Nodes : \E p \in Nodes :
        /\ rnode = [n \in Nodes |-> [epoch |-> 1, state |-> "Active", age |-> 0]]
        /\ urow = [node |-> o, epoch |-> 1, uepoch |-> 1]
        /\ live = [n \in Nodes |-> IF n = o THEN 1 ELSE 0]
        /\ gwUp = TRUE
        /\ stall = 0 /\ stalls = 0
        /\ backoff = [n \in Nodes |-> FALSE]
        /\ proc = [n \in Nodes |-> "Up"]
        /\ epoch = [n \in Nodes |-> 1]
        /\ resuming = [n \in Nodes |-> 0]
        /\ hold = [n \in Nodes |-> FALSE]
        /\ quiet = [n \in Nodes |-> 0]
        /\ mode = [n \in Nodes |-> "ok"]
        /\ recheck = [n \in Nodes |-> FALSE]
        /\ link = [n \in Nodes |-> TRUE]
        /\ uprev = [node |-> p, epoch |-> 1]
        /\ held = [n \in Nodes |-> IF n = o THEN 1 ELSE 0]
        /\ crashes = 0 /\ faults = 0 /\ stallKills = 0 /\ cuts = 0 /\ gwCrashes = 0
        /\ spawnFails = 0 /\ closes = 0

\* The node steps that change what it held (held); every other step keeps it.
NodeHolds(n) == UnitResumed(n) \/ Exit(n) \/ Kill(n) \/ Crash(n)

NodeNext(n) ==
    \/ Spawn(n) \/ SpawnFail(n) \/ BackoffElapsed(n) \/ Register(n)
    \/ PBeat(n) \/ LBeat(n) \/ BeatTimeout(n) \/ ClosingAnswer(n)
    \/ StallKill(n) \/ CloseNode(n)
    \/ MarkEmpty(n) \/ MarkEmptyLost(n) \/ FinalSaveUnit(n)
    \/ Freeze(n) \/ BeatStick(n) \/ GameStall(n) \/ RunOn(n) \/ LinkCut(n) \/ LinkRestore(n)

Next == /\ \/ /\ \/ Tick \/ Sweep \/ GatewayCrash \/ GatewayStart \/ RegistryStall
                 \/ RegistryStallEnd \/ \E n \in Nodes : NodeNext(n)
              /\ UNCHANGED held
           \/ \E n \in Nodes : NodeHolds(n)
        /\ UNCHANGED uprev

Spec == Init /\ [][Next]_vars

\* For safety runs only: the nodes are interchangeable.
NodeSymmetry == Permutations(Nodes)

\* Keeps the unit epochs finite where nodes can be lost and the unit reassigned again and again.
UnitEpochBound == urow.uepoch <= MaxUnitEpoch

\* Liveness: time passes, the loops of the nodes, the Registry and the executor keep running, and
\* an outage ends (a link comes back, a frozen process resumes, the Gateway is restarted). Crashes,
\* cuts, freezes, kills and closes carry no fairness and are bounded by their constants.
\* K: a step of an action that keeps what the node held (Next adds the same).
K(A) == A /\ UNCHANGED <<uprev, held>>
H(A) == A /\ UNCHANGED uprev
Fairness ==
    /\ WF_vars(K(Tick)) /\ WF_vars(K(Sweep)) /\ WF_vars(K(GatewayStart))
    /\ WF_vars(K(RegistryStallEnd))
    /\ \A n \in Nodes :
          /\ WF_vars(K(Spawn(n))) /\ WF_vars(K(BackoffElapsed(n))) /\ WF_vars(K(Register(n)))
          /\ WF_vars(H(Exit(n))) /\ WF_vars(H(Kill(n)))
          /\ WF_vars(K(PBeat(n))) /\ WF_vars(K(LBeat(n))) /\ WF_vars(K(BeatTimeout(n)))
          /\ WF_vars(H(UnitResumed(n)))
          /\ WF_vars(K(MarkEmpty(n))) /\ WF_vars(K(FinalSaveUnit(n)))
          /\ WF_vars(K(RunOn(n))) /\ WF_vars(K(LinkRestore(n)))

FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ \A n \in Nodes : /\ rnode[n].epoch \in Nat /\ rnode[n].state \in RegStates
                        /\ rnode[n].age \in 0..TTL
    /\ urow.node \in Nodes /\ urow.epoch \in Nat /\ urow.uepoch \in Nat
    /\ gwUp \in BOOLEAN
    /\ stall \in 0..(TTL + 1)
    /\ backoff \in [Nodes -> BOOLEAN]
    /\ proc \in [Nodes -> ProcStates]
    /\ epoch \in [Nodes -> Nat] /\ live \in [Nodes -> Nat] /\ resuming \in [Nodes -> Nat]
    /\ hold \in [Nodes -> BOOLEAN]
    /\ quiet \in [Nodes -> 0..TTL]
    /\ mode \in [Nodes -> {"ok", "frozen", "stuck", "stalled"}]
    /\ recheck \in [Nodes -> BOOLEAN]
    /\ link \in [Nodes -> BOOLEAN]
    /\ uprev.node \in Nodes /\ held \in [Nodes -> Nat]

\* S2. The row passes only to an incarnation that is current and Active: never to a Closed, Empty
\* or Dead node, never to an old epoch.
GrantToActive ==
    [][(<<urow'.node, urow'.epoch>> # <<urow.node, urow.epoch>>)
          => ActiveAt(urow'.node, urow'.epoch)]_vars

\* A unit may stay on a retiring node, but no sweep puts another one there.
GrantToServing ==
    [][(<<urow'.node, urow'.epoch>> # <<urow.node, urow.epoch>>)
          => urow'.node \notin Retiring]_vars

\* S3. As S2, and the node's lease has not lapsed ("Suspect" in Orchestration 3.2).
GrantToLive ==
    [][(<<urow'.node, urow'.epoch>> # <<urow.node, urow.epoch>>)
          => (ActiveAt(urow'.node, urow'.epoch) /\ rnode[urow'.node].age < TTL)]_vars

\* S4. Dead is final for the epoch, epochs and the unit epoch only grow, and Empty leaves only by
\* a new registration.
DeadIsFinal ==
    [][/\ \A n \in Nodes :
            /\ rnode'[n].epoch >= rnode[n].epoch
            /\ (rnode[n].state \in {"Dead", "Empty"} /\ rnode'[n].epoch = rnode[n].epoch)
                    => rnode'[n].state = rnode[n].state
       /\ urow'.uepoch >= urow.uepoch]_vars

\* S5. A healthy node that has not held still owns what it simulates: the hold sets before the
\* Registry gives the unit away. For configurations without freezes, stuck loops and stall kills
\* (README, "Properties").
HoldBeforeRelease ==
    \A n \in Nodes :
        (proc[n] = "Up" /\ mode[n] = "ok" /\ live[n] > 0 /\ ~hold[n] /\ ~Reach(n))
            => OwnedBy(n, epoch[n])

\* S6. A node simulates the unit only as the Registry's owner, at the unit epoch of its grids or
\* of its own resume in progress: a node whose unit was given away has stopped.
RegistryKnowsLive ==
    \A n \in Nodes :
        Simulating(n) => OwnedBy(n, epoch[n]) /\ urow.uepoch \in {live[n], resuming[n]}

\* S7. At most one node simulates the unit.
OneSimulating == Cardinality({n \in Nodes : Simulating(n)}) <= 1

\* S10. Only the Registry's own refusal ends a node: its incarnation is no longer accepted, or it
\* reported Empty and the Registry does not have it as Closed.
OnlyRefusedFenced ==
    [][\A n \in Nodes : (proc[n] \in Registered /\ proc'[n] = "Exiting")
          => gwUp /\ (Refused(n) \/ rnode[n].state # "Closed")]_vars

\* S9. A node that never lost its link, never froze or stuck and was not stall-killed is not
\* declared Dead: a long pass in the Registry does not kill the nodes whose heartbeats waited
\* behind it. For configurations without cuts, faults and stall kills (README, "Properties").
ReachableNotDead ==
    \A n \in Nodes : (proc[n] \in Registered /\ Current(n, epoch[n])) => rnode[n].state # "Dead"

\* U1. A step that declares a node Dead (the sweep, a stall kill) never leaves the unit with a lost
\* owner while a candidate could take it, and neither does any sweep (an Empty owner, a restarted
\* one). Without a candidate the row waits for one.
UnitHandedOver ==
    [][(Sweep \/ \E n \in Nodes : rnode'[n].state = "Dead" /\ rnode[n].state # "Dead")
          => ~(UnitLostIn(rnode', urow'.node, urow'.epoch) /\ CandidatesIn(rnode') # {})]_vars

\* U2. A unit whose owner is lost gets an owner that is not.
UnitFindsOwner == UnitOwnerLost ~> ~UnitOwnerLost
\* U3. The unit is simulated again and again.
UnitSimulated == []<>(\E n \in Nodes : Simulating(n))

\* L1. A node whose lease lapsed (Suspect) heartbeats again or is declared Dead.
SuspectResolves == \A n \in Nodes : Lapsed(n) ~> ~Lapsed(n)

\* L2. A Closed node does not stay Closed: it drains to Empty, or it is Dead.
ClosedLeaves == \A n \in Nodes : (rnode[n].state = "Closed") ~> (rnode[n].state # "Closed")

\* L3. The process of an incarnation that is Dead or Empty goes away (Gone).
DeadProcessEnds ==
    \A n \in Nodes :
        (Alive(n) /\ epoch[n] = rnode[n].epoch /\ rnode[n].state \in {"Dead", "Empty"})
            ~> (epoch[n] # rnode[n].epoch)

\* L4. A slot whose process is down gets a registered process again.
SlotRetried == \A n \in Nodes : (proc[n] = "Down") ~> (proc[n] \in Registered)

\* L5. Grids the Registry no longer has as the node's are closed, or become the row's again.
StaleCopyEnds ==
    \A n \in Nodes :
        (Alive(n) /\ live[n] > 0 /\ ~OwnedAt(n, epoch[n], live[n]))
            ~> (live[n] = 0 \/ OwnedAt(n, epoch[n], live[n]))

=============================================================================
