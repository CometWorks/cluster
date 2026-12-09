---------------------------- MODULE NodeLifecycle ----------------------------
(***************************************************************************)
(* The lifecycle of the cluster's regular nodes as the Registry and the    *)
(* node process each see it: registration and epochs, the two heartbeats,  *)
(* the node lease and the partition lease, lease expiry, fencing of a node *)
(* the Registry gave up on, close and drain, and the slot's respawn.       *)
(* One partition stands for everything a node owns.                        *)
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
    MaxGen,             \* state constraint: the partition's generation stays at or below this
    StaleCopyFence      \* TRUE: proposed fix, see README finding F2. FALSE: main.

ASSUME /\ TTL \in Nat /\ TTL >= 2
       /\ MaxCrashes \in Nat /\ MaxFaults \in Nat /\ MaxStallKills \in Nat /\ MaxCuts \in Nat
       /\ MaxGatewayCrashes \in Nat /\ MaxSpawnFails \in Nat /\ MaxCloses \in Nat
       /\ MaxStalls \in Nat
       /\ MaxGen \in Nat /\ StaleCopyFence \in BOOLEAN

VARIABLES
    rnode,      \* Registry: node -> its row: epoch, state and the age of its lease
    rpart,      \* Registry: the partition's ownership row: node, epoch, generation, lease age
    gwUp,       \* the Gateway process (and with it the Registry) is up
    stall,      \* 0: the Registry answers; k > 0: a long pass holds its lock, for k - 1 ticks now
    backoff,    \* executor: node -> the slot waits out a spawn backoff
    proc,       \* node -> state of its process, as the process itself knows it
    epoch,      \* node -> epoch the process registered at, 0 before that
    live,       \* node -> generation of the live copy it holds, 0 if none
    claim,      \* node -> generation of a granted recovery claim it has not loaded yet, 0 if none
    hold,       \* node -> registry hold: no split, merge or new partition id
    quiet,      \* node -> ticks since its ownership heartbeat was last answered
    mode,       \* node -> "ok", "frozen" (whole process stopped), "stuck" (ownership heartbeat loop)
                \* or "stalled" (game thread)
    recheck,    \* node -> its game thread ran on after a long stall and no heartbeat answered since
    link,       \* node -> its link to the Gateway is up
    crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls  \* budgets used

vars == <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck,
          link, crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

NoNode == "no node"
Unowned(g) == [node |-> NoNode, epoch |-> 0, gen |-> g, age |-> 0]

RegStates == {"None", "Active", "Closed", "Empty", "Dead"}
ProcStates == {"Down", "Starting", "Up", "Closed", "Exiting"}
Registered == {"Up", "Closed"}      \* the process runs its loops
Alive(n) == proc[n] # "Down"

Min(a, b) == IF a < b THEN a ELSE b

\* Ticks without an answered heartbeat after which a node holds its topology at the latest: half the
\* lease the answer named (LeaseSelfFence.HoldDue, SE-2344). A request that times out sets it sooner.
HoldAfter == TTL \div 2

-----------------------------------------------------------------------------
(* Registry reads *)

Leased(n) == rnode[n].state \in {"Active", "Closed"}
Lapsed(n) == Leased(n) /\ rnode[n].age >= TTL

\* RequireNode: the request names the current incarnation.
Current(n, e) == rnode[n].epoch = e /\ rnode[n].state # "None"
\* SE-2343: RequireNode also refuses an incarnation whose lease lapsed and was not swept yet, as it
\* refuses a Dead one. The sweep's own rules decide (a held lease, the start-up hold and a late sweep
\* that will shield the leases do not lapse); here the lease ages only while the Registry runs.
Accepted(n, e) == Current(n, e) /\ ~Lapsed(n)
\* RequireRegularActiveNode
ActiveAt(n, e) == Accepted(n, e) /\ rnode[n].state = "Active"

OwnedBy(n, e) == rpart.node = n /\ rpart.epoch = e
OwnedAt(n, e, g) == OwnedBy(n, e) /\ rpart.gen = g

\* ClaimPartition's "owned by live node": the owner's incarnation is current, not gone, and the
\* partition lease has not lapsed.
OwnerLive ==
    /\ rpart.node # NoNode
    /\ rnode[rpart.node].epoch = rpart.epoch
    /\ Leased(rpart.node)
    /\ rpart.age < TTL

Released(r) == Unowned(r.gen + 1)

\* The Registry answers requests: its process is up and no long pass holds its lock.
Serving == gwUp /\ stall = 0

\* The node can reach the Registry.
Reach(n) == link[n] /\ Serving

-----------------------------------------------------------------------------
(* Node reads *)

\* SE-2340 (F1): the node holds its simulation once its ownership heartbeat went unanswered for one
\* tick less than the lease the answer named (LeaseSelfFence), after a game-thread stall until a
\* heartbeat sent after it is answered, and from a 409 until it exits. Checked on every frame.
SelfFenced(n) == quiet[n] >= TTL - 1 \/ recheck[n] \/ proc[n] = "Exiting"

\* The node advances a live copy of the partition.
Simulating(n) == Alive(n) /\ mode[n] \notin {"frozen", "stalled"} /\ live[n] > 0 /\ ~SelfFenced(n)

\* What a crash or an exit leaves of the process.
Stopped(n) ==
    /\ proc' = [proc EXCEPT ![n] = "Down"]
    /\ epoch' = [epoch EXCEPT ![n] = 0]
    /\ live' = [live EXCEPT ![n] = 0]
    /\ claim' = [claim EXCEPT ![n] = 0]
    /\ hold' = [hold EXCEPT ![n] = FALSE]
    /\ quiet' = [quiet EXCEPT ![n] = 0]
    /\ mode' = [mode EXCEPT ![n] = "ok"]
    /\ recheck' = [recheck EXCEPT ![n] = FALSE]

Budgets == <<crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

-----------------------------------------------------------------------------
(* The clock *)

\* The ownership heartbeat loop runs (it has its own thread, so a stalled game thread does not stop it).
Beating == {"ok", "stalled"}

\* A node whose loops run and reach the Registry has both heartbeats answered in every period. One
\* that does not reach it holds its topology once HoldAfter periods went unanswered.
Punctual(n) ==
    /\ (proc[n] \in Registered /\ mode[n] \in Beating /\ Reach(n)) => quiet[n] = 0
    /\ (proc[n] \in Registered /\ mode[n] # "frozen" /\ Reach(n) /\ Current(n, epoch[n])
            /\ Leased(n)) => rnode[n].age = 0
    /\ (proc[n] \in Registered /\ mode[n] \in Beating /\ ~Reach(n))
            => (quiet[n] < HoldAfter \/ hold[n])

\* One heartbeat period passes. The Registry's leases age only while it runs: a restarted Registry
\* shields every lease for one TTL (GatewayStart). They age while a long pass holds the lock, too.
Tick ==
    /\ \A n \in Nodes : Punctual(n)
    /\ quiet' = [n \in Nodes |-> IF proc[n] \in Registered \cup {"Exiting"}
                                    THEN Min(TTL, quiet[n] + 1) ELSE quiet[n]]
    /\ IF gwUp
          THEN /\ rnode' = [n \in Nodes |->
                              IF Leased(n) THEN [rnode[n] EXCEPT !.age = Min(TTL, @ + 1)]
                              ELSE rnode[n]]
               /\ rpart' = IF rpart.node # NoNode
                              THEN [rpart EXCEPT !.age = Min(TTL, @ + 1)] ELSE rpart
          ELSE UNCHANGED <<rnode, rpart>>
    /\ stall' = IF stall > 0 THEN Min(TTL + 1, stall + 1) ELSE 0
    /\ UNCHANGED <<gwUp, backoff, proc, epoch, live, claim, hold, mode, recheck, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* Spawn, registration and exit *)

\* The executor starts the slot's process.
Spawn(n) ==
    /\ proc[n] = "Down" /\ ~backoff[n]
    /\ proc' = [proc EXCEPT ![n] = "Starting"]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* The process dies or gives up before it registered (join timeout, rejection, bad host).
SpawnFail(n) ==
    /\ proc[n] = "Starting"
    /\ spawnFails < MaxSpawnFails
    /\ spawnFails' = spawnFails + 1
    /\ proc' = [proc EXCEPT ![n] = "Down"]
    /\ backoff' = [backoff EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, gwCrashes, closes, stalls>>

BackoffElapsed(n) ==
    /\ backoff[n]
    /\ backoff' = [backoff EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* RegisterNode: a new incarnation replaces the slot's row, whatever its state, at the next epoch.
\* The rows the old incarnation owned stay until their lease lapses or another node claims them.
Register(n) ==
    /\ proc[n] = "Starting" /\ Reach(n)
    /\ rnode' = [rnode EXCEPT ![n] = [epoch |-> @.epoch + 1, state |-> "Active", age |-> 0]]
    /\ epoch' = [epoch EXCEPT ![n] = rnode[n].epoch + 1]
    /\ proc' = [proc EXCEPT ![n] = "Up"]
    /\ UNCHANGED <<rpart, gwUp, stall, backoff, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* The process leaves by itself: a fenced node discards what it owns without saving, an Empty node
\* has nothing left. The exit watchdog bounds both.
Exit(n) ==
    /\ proc[n] = "Exiting" /\ mode[n] # "frozen"
    /\ Stopped(n)
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, link>>
    /\ UNCHANGED Budgets

\* The executor kills the process of an incarnation the Registry has as Dead or Empty.
Kill(n) ==
    /\ Alive(n) /\ Reach(n)
    /\ Current(n, epoch[n]) /\ rnode[n].state \in {"Dead", "Empty"}
    /\ Stopped(n)
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* Heartbeats *)

\* What a heartbeat answered with 409 does: the incarnation is fenced, it discards and exits.
Refused(n) == ~Accepted(n, epoch[n]) \/ rnode[n].state = "Dead"

\* The ownership heartbeat (RegistryLoop): renews the node lease and the lease of the partition
\* the node reports at the row's generation. Its answer releases the hold, tells the node that it
\* is Closed, and names the partitions the Registry has for it: a live copy of a partition that
\* is not among them is discarded, a pending claim that is not the row's is dropped.
\* main compares the live copy by partition id only, and neither reports nor judges a pending claim
\* of a partition it holds a copy of. With StaleCopyFence both are compared by generation.
PBeat(n) ==
    /\ proc[n] \in Registered /\ mode[n] \in Beating /\ Reach(n)
    /\ IF Refused(n)
          THEN /\ proc' = [proc EXCEPT ![n] = "Exiting"]
               /\ UNCHANGED <<rnode, rpart, live, claim, hold, quiet, recheck>>
          ELSE LET mine == OwnedBy(n, epoch[n])
                   reported == IF StaleCopyFence \/ live[n] = 0
                                  THEN {live[n], claim[n]} \ {0} ELSE {live[n]}
                   keepLive == mine /\ (StaleCopyFence => rpart.gen = live[n])
                   keepClaim == (mine /\ rpart.gen = claim[n])
                                    \/ (~StaleCopyFence /\ live[n] > 0)
               IN  /\ rnode' = [rnode EXCEPT ![n].age = 0]
                   /\ rpart' = IF mine /\ rpart.gen \in reported
                                  THEN [rpart EXCEPT !.age = 0] ELSE rpart
                   /\ live' = [live EXCEPT ![n] = IF keepLive THEN @ ELSE 0]
                   /\ claim' = [claim EXCEPT ![n] = IF keepClaim THEN @ ELSE 0]
                   /\ hold' = [hold EXCEPT ![n] = FALSE]
                   /\ quiet' = [quiet EXCEPT ![n] = 0]
                   /\ recheck' = [recheck EXCEPT ![n] = FALSE]
                   /\ proc' = [proc EXCEPT ![n] = IF rnode[n].state = "Closed"
                                                     THEN "Closed" ELSE @]
    /\ UNCHANGED <<gwUp, stall, backoff, epoch, mode, link>>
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
    /\ UNCHANGED <<rpart, gwUp, stall, backoff, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* A registry request got no answer: the node holds its topology (NoteRegistryReachable).
BeatTimeout(n) ==
    /\ proc[n] \in Registered /\ mode[n] \in Beating /\ ~Reach(n)
    /\ ~hold[n]
    /\ hold' = [hold EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* The Registry's sweep and its other verdicts *)

\* ExpireLeases, one pass under the lock: every node whose lease lapsed is Dead, and the row is
\* released at the next generation when its owner is one of them or its own lease lapsed.
Sweep ==
    LET dead == {n \in Nodes : Lapsed(n)}
        release == /\ rpart.node # NoNode
                   /\ \/ rpart.node \in dead /\ rnode[rpart.node].epoch = rpart.epoch
                      \/ rpart.age >= TTL
    IN  /\ Serving
        /\ dead # {} \/ release
        /\ rnode' = [n \in Nodes |-> IF n \in dead THEN [rnode[n] EXCEPT !.state = "Dead"]
                                     ELSE rnode[n]]
        /\ rpart' = IF release THEN Released(rpart) ELSE rpart
        /\ UNCHANGED <<gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
        /\ UNCHANGED Budgets

\* The stall kill of ExpireLeases: the node heartbeats, its simulation frame has not moved for
\* SimulationStallKill. Dead and released in one pass, with a fresh lease. The node may run on.
\* The Registry sees no frame move while the game thread stalls, until a heartbeat after the stall
\* reports one (recheck), and while the ownership heartbeat, which carries the frame, is silent.
\* PR 303 (SE-2330) removed one more way to it: a node that heartbeat and answered no control
\* request was declared dead after 180 s.
StallKill(n) ==
    /\ Serving /\ Leased(n)
    /\ mode[n] = "stalled" \/ recheck[n] \/ quiet[n] >= TTL
    /\ stallKills < MaxStallKills
    /\ stallKills' = stallKills + 1
    /\ rnode' = [rnode EXCEPT ![n].state = "Dead"]
    /\ rpart' = IF OwnedBy(n, rnode[n].epoch) THEN Released(rpart) ELSE rpart
    /\ UNCHANGED <<gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED <<crashes, faults, cuts, gwCrashes, spawnFails, closes, stalls>>

\* CloseNode, and every other way to Closed: rotation, a reported save failure, the stall drain.
CloseNode(n) ==
    /\ Serving /\ rnode[n].state = "Active" /\ ~Lapsed(n)
    /\ closes < MaxCloses
    /\ closes' = closes + 1
    /\ rnode' = [rnode EXCEPT ![n].state = "Closed"]
    /\ UNCHANGED <<rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, gwCrashes, spawnFails, stalls>>

-----------------------------------------------------------------------------
(* Ownership: recovery claims, loads, saves, drain *)

\* ClaimRecoveries and ClaimPartition (the replication loop and the startup claim): an Active node
\* is given the row unless a live owner holds it. On main the node does not look at what it holds
\* itself; with StaleCopyFence it closes an older copy of the partition when the claim is granted.
\* A node may hold its recovery claims back (at capacity; its voxel replica behind the World
\* Authority, SE-2326, for a bounded time). Claim carries no fairness, so that is a behavior here.
Claim(n) ==
    /\ proc[n] = "Up" /\ mode[n] # "frozen" /\ Reach(n)
    /\ claim[n] = 0
    /\ ActiveAt(n, epoch[n])
    /\ ~OwnedBy(n, epoch[n])
    /\ ~OwnerLive
    /\ rpart' = [node |-> n, epoch |-> epoch[n], gen |-> rpart.gen + 1, age |-> 0]
    /\ claim' = [claim EXCEPT ![n] = rpart.gen + 1]
    /\ live' = [live EXCEPT ![n] = IF StaleCopyFence THEN 0 ELSE @]
    /\ UNCHANGED <<rnode, gwUp, stall, backoff, proc, epoch, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* The game thread loads the claimed partition from its newest save. Entities it still has from
\* an older copy are kept and adopted (create-if-absent). Until the load completes the node saves
\* nothing of the partition, refuses its capture and reports the claim without members (SE-2311).
Load(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ claim[n] > 0
    /\ live' = [live EXCEPT ![n] = claim[n]]
    /\ claim' = [claim EXCEPT ![n] = 0]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* RegisterSave accepts a save of the row's owner at the row's generation, from an incarnation
\* that is current and neither Dead nor Empty.
SaveAccepted(n) ==
    /\ Accepted(n, epoch[n]) /\ rnode[n].state \notin {"Dead", "Empty"}
    /\ OwnedAt(n, epoch[n], live[n])

\* A refused save registration is the other way a running node learns that its copy is stale:
\* the fenced-orphan purge closes it. Only a refusal for ownership counts: a SaveId that is
\* catalogued with other content is refused too, and the node moves on to a free number (SE-2345).
SaveRefused(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok" /\ Reach(n)
    /\ live[n] > 0
    /\ ~SaveAccepted(n)
    /\ live' = [live EXCEPT ![n] = 0]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* A Closed node saves its partition a last time and releases it unowned (ReleasePartition).
DrainRelease(n) ==
    /\ proc[n] = "Closed" /\ mode[n] = "ok" /\ Reach(n)
    /\ live[n] > 0
    /\ Accepted(n, epoch[n]) /\ rnode[n].state # "Dead"
    /\ OwnedAt(n, epoch[n], live[n])
    /\ rpart' = Released(rpart)
    /\ live' = [live EXCEPT ![n] = 0]
    /\ UNCHANGED <<rnode, gwUp, stall, backoff, proc, epoch, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* MarkEmpty, posted by the ownership heartbeat loop of a Closed node that holds nothing. A refusal
\* (the Registry still has a row for the node) is a 409 on that loop, which fences the node.
MarkEmpty(n) ==
    /\ proc[n] = "Closed" /\ mode[n] = "ok" /\ Reach(n)
    /\ live[n] = 0 /\ claim[n] = 0
    /\ rnode' = IF Accepted(n, epoch[n]) /\ rnode[n].state = "Closed" /\ ~OwnedBy(n, epoch[n])
                   THEN [rnode EXCEPT ![n].state = "Empty"] ELSE rnode
    /\ proc' = [proc EXCEPT ![n] = "Exiting"]
    /\ UNCHANGED <<rpart, gwUp, stall, backoff, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------
(* Failures *)

Crash(n) ==
    /\ Alive(n)
    /\ crashes < MaxCrashes
    /\ crashes' = crashes + 1
    /\ Stopped(n)
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, link>>
    /\ UNCHANGED <<faults, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The whole process stops running (SIGSTOP, a long pause, a livelock) and later runs on where it
\* was: no heartbeat, no simulation, and it notices nothing.
Freeze(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ faults < MaxFaults
    /\ faults' = faults + 1
    /\ mode' = [mode EXCEPT ![n] = "frozen"]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, recheck,
                   link>>
    /\ UNCHANGED <<crashes, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The ownership heartbeat loop is stuck in a slow call. The liveness heartbeat and the game run on.
BeatStick(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ faults < MaxFaults
    /\ faults' = faults + 1
    /\ mode' = [mode EXCEPT ![n] = "stuck"]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, recheck,
                   link>>
    /\ UNCHANGED <<crashes, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* The game thread stops in one long call (a slow load, a livelock); the heartbeat threads run on and
\* report the same frame, which the Registry reads as a simulation stall (StallKill).
GameStall(n) ==
    /\ proc[n] \in Registered /\ mode[n] = "ok"
    /\ faults < MaxFaults
    /\ faults' = faults + 1
    /\ mode' = [mode EXCEPT ![n] = "stalled"]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, recheck,
                   link>>
    /\ UNCHANGED <<crashes, stallKills, cuts, gwCrashes, spawnFails, closes, stalls>>

\* After a game-thread stall the node holds its simulation until a heartbeat sent after it is
\* answered (LeaseSelfFence.Frame): the Registry may have stall-killed it meanwhile. A frozen process
\* needs no such step: its heartbeats stopped too, and quiet covers it.
Resume(n) ==
    /\ mode[n] # "ok"
    /\ mode' = [mode EXCEPT ![n] = "ok"]
    /\ recheck' = [recheck EXCEPT ![n] = IF mode[n] = "stalled" THEN TRUE ELSE @]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, link>>
    /\ UNCHANGED Budgets

LinkCut(n) ==
    /\ link[n]
    /\ cuts < MaxCuts
    /\ cuts' = cuts + 1
    /\ link' = [link EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck>>
    /\ UNCHANGED <<crashes, faults, stallKills, gwCrashes, spawnFails, closes, stalls>>

LinkRestore(n) ==
    /\ ~link[n]
    /\ link' = [link EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<rnode, rpart, gwUp, stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck>>
    /\ UNCHANGED Budgets

\* The Gateway process stops: a crash, a restart, or a Gateway swap onto another build (SE-2104),
\* which exits on purpose and is started again within seconds.
GatewayCrash ==
    /\ gwUp
    /\ gwCrashes < MaxGatewayCrashes
    /\ gwCrashes' = gwCrashes + 1
    /\ gwUp' = FALSE
    /\ stall' = 0
    /\ UNCHANGED <<rnode, rpart, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, spawnFails, closes, stalls>>

\* The Registry comes back with its rows and expires nothing for one TTL (_expiryHoldUntil): every
\* lease starts over.
GatewayStart ==
    /\ ~gwUp
    /\ gwUp' = TRUE
    /\ rnode' = [n \in Nodes |-> [rnode[n] EXCEPT !.age = 0]]
    /\ rpart' = [rpart EXCEPT !.age = 0]
    /\ UNCHANGED <<stall, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

\* A long pass takes the Registry's lock (PlanRetention bringing archived saves back after a
\* restore, SE-2298): no request is answered and the sweep waits, while the clock runs on. It
\* starts right after a sweep, so no lease has lapsed yet.
RegistryStall ==
    /\ Serving
    /\ stalls < MaxStalls
    /\ \A n \in Nodes : ~Lapsed(n)
    /\ ~(rpart.node # NoNode /\ rpart.age >= TTL)
    /\ stalls' = stalls + 1
    /\ stall' = 1
    /\ UNCHANGED <<rnode, rpart, gwUp, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED <<crashes, faults, stallKills, cuts, gwCrashes, spawnFails, closes>>

\* The pass lets go of the lock. Once the pass held it for half a TTL or more, the late sweep
\* (ExpireLeases, StallShield.cs, SE-2298) first gives every lease one TTL, as GatewayStart does, so
\* it cannot declare Dead a node whose heartbeat waited behind the pass.
RegistryStallEnd ==
    /\ gwUp /\ stall > 0
    /\ stall' = 0
    /\ IF stall - 1 >= TTL \div 2
          THEN /\ rnode' = [n \in Nodes |-> IF Leased(n) THEN [rnode[n] EXCEPT !.age = 0]
                                            ELSE rnode[n]]
               /\ rpart' = [rpart EXCEPT !.age = 0]
          ELSE UNCHANGED <<rnode, rpart>>
    /\ UNCHANGED <<gwUp, backoff, proc, epoch, live, claim, hold, quiet, mode, recheck, link>>
    /\ UNCHANGED Budgets

-----------------------------------------------------------------------------

\* A serving cluster: every node registered at epoch 1, one of them owns the partition.
Init ==
    \E o \in Nodes :
        /\ rnode = [n \in Nodes |-> [epoch |-> 1, state |-> "Active", age |-> 0]]
        /\ rpart = [node |-> o, epoch |-> 1, gen |-> 1, age |-> 0]
        /\ live = [n \in Nodes |-> IF n = o THEN 1 ELSE 0]
        /\ gwUp = TRUE
        /\ stall = 0 /\ stalls = 0
        /\ backoff = [n \in Nodes |-> FALSE]
        /\ proc = [n \in Nodes |-> "Up"]
        /\ epoch = [n \in Nodes |-> 1]
        /\ claim = [n \in Nodes |-> 0]
        /\ hold = [n \in Nodes |-> FALSE]
        /\ quiet = [n \in Nodes |-> 0]
        /\ mode = [n \in Nodes |-> "ok"]
        /\ recheck = [n \in Nodes |-> FALSE]
        /\ link = [n \in Nodes |-> TRUE]
        /\ crashes = 0 /\ faults = 0 /\ stallKills = 0 /\ cuts = 0 /\ gwCrashes = 0
        /\ spawnFails = 0 /\ closes = 0

NodeNext(n) ==
    \/ Spawn(n) \/ SpawnFail(n) \/ BackoffElapsed(n) \/ Register(n) \/ Exit(n) \/ Kill(n)
    \/ PBeat(n) \/ LBeat(n) \/ BeatTimeout(n)
    \/ StallKill(n) \/ CloseNode(n)
    \/ Claim(n) \/ Load(n) \/ SaveRefused(n) \/ DrainRelease(n) \/ MarkEmpty(n)
    \/ Crash(n) \/ Freeze(n) \/ BeatStick(n) \/ GameStall(n) \/ Resume(n) \/ LinkCut(n) \/ LinkRestore(n)

Next == Tick \/ Sweep \/ GatewayCrash \/ GatewayStart \/ RegistryStall \/ RegistryStallEnd
        \/ \E n \in Nodes : NodeNext(n)

Spec == Init /\ [][Next]_vars

\* For safety runs only: the nodes are interchangeable.
NodeSymmetry == Permutations(Nodes)

\* Keeps the generations finite where a faulty node can claim, lose and claim again.
GenBound == rpart.gen <= MaxGen

\* Liveness: time passes, the loops of the nodes, the Registry and the executor keep running, and
\* an outage ends (a link comes back, a frozen process resumes, the Gateway is restarted). Crashes,
\* cuts, freezes, kills and closes carry no fairness and are bounded by their constants.
Fairness ==
    /\ WF_vars(Tick) /\ WF_vars(Sweep) /\ WF_vars(GatewayStart) /\ WF_vars(RegistryStallEnd)
    /\ \A n \in Nodes :
          /\ WF_vars(Spawn(n)) /\ WF_vars(BackoffElapsed(n)) /\ WF_vars(Register(n))
          /\ WF_vars(Exit(n)) /\ WF_vars(Kill(n))
          /\ WF_vars(PBeat(n)) /\ WF_vars(LBeat(n)) /\ WF_vars(BeatTimeout(n))
          /\ WF_vars(Load(n)) /\ WF_vars(SaveRefused(n)) /\ WF_vars(DrainRelease(n))
          /\ WF_vars(MarkEmpty(n))
          /\ WF_vars(Resume(n)) /\ WF_vars(LinkRestore(n))

FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ \A n \in Nodes : /\ rnode[n].epoch \in Nat /\ rnode[n].state \in RegStates
                        /\ rnode[n].age \in 0..TTL
    /\ rpart.node \in Nodes \cup {NoNode} /\ rpart.epoch \in Nat /\ rpart.gen \in Nat
    /\ rpart.age \in 0..TTL
    /\ gwUp \in BOOLEAN
    /\ stall \in 0..(TTL + 1)
    /\ backoff \in [Nodes -> BOOLEAN]
    /\ proc \in [Nodes -> ProcStates]
    /\ epoch \in [Nodes -> Nat] /\ live \in [Nodes -> Nat] /\ claim \in [Nodes -> Nat]
    /\ hold \in [Nodes -> BOOLEAN]
    /\ quiet \in [Nodes -> 0..TTL]
    /\ mode \in [Nodes -> {"ok", "frozen", "stuck", "stalled"}]
    /\ recheck \in [Nodes -> BOOLEAN]
    /\ link \in [Nodes -> BOOLEAN]

\* S1. The row never names an incarnation the Registry has as Dead or Empty: every way to Dead
\* releases the row in the same step, so nothing can be written under a dead epoch.
OwnerNotDead ==
    (rpart.node # NoNode /\ rnode[rpart.node].epoch = rpart.epoch)
        => rnode[rpart.node].state \in {"Active", "Closed"}

\* S2. The row passes only to an incarnation that is current and Active: never to a Closed, Empty
\* or Dead node, never to an old epoch.
GrantToActive ==
    [][(rpart'.node # NoNode /\ <<rpart'.node, rpart'.epoch>> # <<rpart.node, rpart.epoch>>)
          => ActiveAt(rpart'.node, rpart'.epoch)]_vars

\* S3. As S2, and the node's lease has not lapsed ("Suspect" in Orchestration 3.2).
GrantToLive ==
    [][(rpart'.node # NoNode /\ <<rpart'.node, rpart'.epoch>> # <<rpart.node, rpart.epoch>>)
          => (ActiveAt(rpart'.node, rpart'.epoch) /\ rnode[rpart'.node].age < TTL)]_vars

\* S4. Dead is final for the epoch, epochs and the generation only grow, and Empty leaves only by
\* a new registration.
DeadIsFinal ==
    [][/\ \A n \in Nodes :
            /\ rnode'[n].epoch >= rnode[n].epoch
            /\ (rnode[n].state \in {"Dead", "Empty"} /\ rnode'[n].epoch = rnode[n].epoch)
                    => rnode'[n].state = rnode[n].state
       /\ rpart'.gen >= rpart.gen]_vars

\* S5. A healthy node that has not held its topology still owns what it simulates: the hold sets
\* before the Registry gives the lease away. For configurations without freezes, stuck loops and
\* stall kills (README, "Properties").
HoldBeforeRelease ==
    \A n \in Nodes :
        (proc[n] = "Up" /\ mode[n] = "ok" /\ live[n] > 0 /\ ~hold[n] /\ ~Reach(n))
            => OwnedBy(n, epoch[n])

\* S6. A node simulates the partition only as the Registry's owner at that generation: a node
\* whose lease was given away has stopped. This is what the Handover model assumes.
RegistryKnowsLive ==
    \A n \in Nodes : Simulating(n) => OwnedAt(n, epoch[n], live[n])

\* S7. At most one node simulates the partition.
OneSimulating == Cardinality({n \in Nodes : Simulating(n)}) <= 1

\* S8. A node is never granted a claim of the partition while it still holds a copy of it.
NoClaimOverCopy == \A n \in Nodes : ~(live[n] > 0 /\ claim[n] > 0)

\* S9. A node that never lost its link, never froze or stuck and was not stall-killed is not
\* declared Dead: a long pass in the Registry does not kill the nodes whose heartbeats waited behind
\* it. For configurations without cuts, faults and stall kills (README, "Properties").
ReachableNotDead ==
    \A n \in Nodes : (proc[n] \in Registered /\ Current(n, epoch[n])) => rnode[n].state # "Dead"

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

\* L5. A copy the Registry no longer has as the node's is closed, or becomes the row's again.
StaleCopyEnds ==
    \A n \in Nodes :
        (Alive(n) /\ live[n] > 0 /\ ~OwnedAt(n, epoch[n], live[n]))
            ~> (live[n] = 0 \/ OwnedAt(n, epoch[n], live[n]))

=============================================================================
