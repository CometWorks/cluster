--------------------------- MODULE RegionLinkLoss ---------------------------
(***************************************************************************)
(* Multi-region link loss: a main host (Gateway, Registry, World           *)
(* Authority, main relay, node m) and a region host (region relay, node r) *)
(* joined by a link that can be cut and restored at any time. One unit,    *)
(* one client on each relay, and the character row of the region client.  *)
(*                                                                         *)
(* The model has a clock. Every timer of the hold is a small counter that  *)
(* Tick advances: the node lease, the Registry's link-loss window, the     *)
(* region relay's IPC hold, the Gateway's hold of that relay's sessions    *)
(* and r's self-fence. Tick waits for every step that is due (Urgent), so  *)
(* the timers fire in the order of their lengths and ties are explored     *)
(* both ways.                                                              *)
(*                                                                         *)
(* The unit lives on its owner's lease. The sweep that declares r Dead     *)
(* gives it to m, which resumes it from the Registry's save; r holds its   *)
(* simulation once its heartbeat went unanswered for a lease (the          *)
(* self-fence, SE-2340). The body of the region client is alone on r and   *)
(* is loaded from its save on a serving node once r is lost.               *)
(*                                                                         *)
(* README.md maps the state and the actions to Plan/MultiRegion.md,        *)
(* Docs/GhostGrids.md and the code. A switch is a fix in the code; FALSE   *)
(* gives the code without that fix.                                        *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, TLC

CONSTANTS
    TTL,            \* node lease, in ticks
    Hold,           \* regionLink.holdSeconds: Registry window, relay hold, Gateway relay hold
    Quiet,          \* LinkLossQuiet: a cut this soon after a return continues the window
    Detect,         \* IPC and node link liveness: a cut is noticed after this many ticks
    SaveEvery,      \* a save reaches the Registry at least this often while it can
    MaxCuts,        \* link cuts in one behavior
    MaxCrashes,     \* crashes of the region node
    MaxGwRestarts,  \* Gateway restarts
    VoxelFence,         \* SE-2445 (PR 336): a Dead epoch's voxel journal entries are refused and
                        \* its voxel outbox is dropped.
    StorageFence,       \* SE-2446 (PR 279): the storage service refuses a Dead epoch's writes.
    SnapshotByConnection, \* SE-2478 (PR 347): a sessions snapshot reconciles only sessions that
                          \* joined on an earlier relay connection.
    StorageGrace,       \* SE-2446: while the Registry gives no verdict, the storage service
                        \* admits a write if the connection's last verdict was "member" and is
                        \* younger than this many ticks (lease time less one ping). 0: no write
                        \* without a verdict.
    StallKill,          \* SimulationStallKill in ticks: the sweep ends a node whose last
                        \* frame report is this old. 0: the stall clock is not modeled.
    StallFromHeard,     \* SE-2503 (PR 371): the stall clock counts only while heartbeats arrive.
                        \* A heartbeat after half a TTL of silence forgives it, and the stall
                        \* branch skips a node not heard for half a TTL. FALSE: only the frame
                        \* heartbeat forgives, only a lapsed lease's silence.
    Skew,               \* SE-2508: a second node of r's host is still heard this many ticks
                        \* into a cut. 0: no second node modeled.
    SiblingWait,        \* SE-2508 (PR 372): a lapsed lease whose host still had a node heard in
                        \* the last half TTL waits one more TTL for the window decision. FALSE:
                        \* it is the node's own failure at once.
    FrameOnLiveness,    \* SE-2509 (PR 373): the liveness heartbeat carries the simulation frame
                        \* too. FALSE (0.3.63 to 0.3.65): only the persistence heartbeat does.
    FrameLag,           \* after a return the frame heartbeat may come this many ticks after the
                        \* liveness one (its loop sat in a request timeout). 0: at once.
    MaxLeaks            \* heartbeats of r (liveness or frame) that get through during a cut

ASSUME /\ TTL \in Nat \ {0} /\ Detect <= TTL /\ Hold \in Nat \ {0} /\ Quiet \in Nat
       /\ Detect \in Nat \ {0} /\ SaveEvery \in Nat \ {0}
       /\ MaxCuts \in Nat /\ MaxCrashes \in Nat /\ MaxGwRestarts \in Nat
       /\ VoxelFence \in BOOLEAN /\ StorageFence \in BOOLEAN
       /\ StorageGrace \in Nat /\ SnapshotByConnection \in BOOLEAN
       /\ StallKill \in Nat /\ (StallKill = 0 \/ StallKill > TTL) /\ StallFromHeard \in BOOLEAN
       /\ Skew \in Nat /\ SiblingWait \in BOOLEAN /\ FrameOnLiveness \in BOOLEAN
       /\ FrameLag \in Nat /\ MaxLeaks \in Nat

VARIABLES
    link,       \* the link between the hosts is up
    reg,        \* the Registry: the unit row, r's node row and lease age, window, the age of r's
                \* last frame report (stall) and of its last heartbeat (heard)
    up,         \* r's process runs
    ep,         \* epoch of r's current incarnation
    live,       \* node -> unit epoch at which it holds the unit, 0 if it does not
    unsaved,    \* ticks the owner simulated since a save reached the Registry
    lost,       \* history: the largest unsaved a takeover from the save threw away
    cl,         \* client -> session: play, held or gone; the node; the relay
    gwHas,      \* client -> the Gateway knows its session
    cutAge,     \* ticks since the link went down
    rhold,      \* the region relay's IPC hold: none, hold (with its age), over; and the ticks
                \* since it came back from a hold (back; Quiet when there is none to continue)
    gwLost,     \* the Gateway's view of the region relay's IPC: lost, for how long, and back
    budget,     \* failures used: cuts, crashes, Gateway restarts, leaks
    outbox,     \* writes of r's Dead epoch that wait to be sent: wa, voxel, storage
    snap,       \* the region relay's sessions snapshot: sent at Ready, not yet reconciled
                \* (pending), whether it ends a hold that had not run out (inHold), and the
                \* clients that joined through the new connection meanwhile (fresh)
    st,         \* the storage service: Registry unreachable (down), and the age of r's
                \* connection's last "member" verdict (-1: none)
    hist,       \* history flags that the properties read
    rquiet,     \* ticks since r's last answered persistence heartbeat (its self-fence clock)
    chr,        \* the character row of the region client's body: the node and epoch
    bodyR       \* r's process holds that body

vars == <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, budget,
          outbox, snap, st, hist, rquiet, chr, bodyR>>
uvars == <<rquiet, chr, bodyR>>

M == "m"
R == "r"
Nodes == {M, R}
Clients == {"cm", "cr"}
\* What a node writes to the main host outside the heartbeat: World Authority commands (WaOutbox),
\* voxel journal entries (VoxelJournalService outbox) and plugin shared data (StorageClient).
Writes == {"wa", "voxel", "storage"}

Max(a, b) == IF a >= b THEN a ELSE b
Min(a, b) == IF a <= b THEN a ELSE b
UnsavedCap == SaveEvery + (2 + MaxLeaks) * (TTL + Hold) + Hold + Skew + 3

NoWin == [st |-> "none", age |-> 0, since |-> 0, expired |-> FALSE]
NoHold == [st |-> "none", age |-> 0, back |-> Quiet]
NoLost == [on |-> FALSE, age |-> 0, back |-> Quiet]
Row(n, e, g) == [node |-> n, ep |-> e, gen |-> g]

-----------------------------------------------------------------------------
(* Registry reads *)

Lapsed == reg.lease >= TTL
\* The lease counts on for a TTL after it lapsed when a second node is modeled (SiblingWait's
\* bound).
LeaseCap == IF Skew > 0 THEN 2 * TTL ELSE TTL
\* LinkLossHeld: another node of the host was heard in the last half TTL, so r failed on its own.
SibLive == Skew > 0 /\ 2 * reg.sib < TTL
\* SE-2508: with SiblingWait such a lapse waits until a TTL after it before it is r's own failure.
SibWaits == SiblingWait /\ SibLive /\ reg.lease < 2 * TTL
\* LinkLossOpen: the window holds right now.
Held == reg.win.st = "open" /\ reg.win.age < Hold
\* A lapsed lease that nothing holds: the next read opens the window or expires the node.
SweepDue == reg.rState = "Active" /\ Lapsed /\ ~Held /\ ~SibWaits
\* The stall branch of ExpireLeases: a live lease whose last frame report is StallKill old.
\* LinkLossHeld holds nothing for a live lease, so only an open window keeps the node. With
\* StallFromHeard it needs a heartbeat in the last half TTL: a silent node is the lease's to end.
StallDue == /\ StallKill > 0 /\ reg.rState = "Active" /\ ~Lapsed /\ reg.stall >= StallKill
            /\ ~Held /\ (StallFromHeard => 2 * reg.heard < TTL)
\* ForgiveFrozenSilence: the silence before this heartbeat is forgiven.
\* Once per StallKill (reg.fgv: ticks since the last forgiveness), so a process that keeps freezing
\* whole still accrues stall time.
Forgiven == IF StallFromHeard THEN 2 * reg.heard >= TTL /\ reg.fgv >= StallKill ELSE Lapsed
\* The rate limit's stamp after a heartbeat.
Fgv == IF StallKill > 0 /\ StallFromHeard /\ Forgiven THEN 0 ELSE reg.fgv
\* LinkLossPause: the region tier pauses while the window holds and for Quiet after a return.
Paused == Held \/ (reg.win.st = "resumed" /\ reg.win.since < Quiet)

NodeActive(n, e) == n = M \/ (reg.rEp = e /\ reg.rState = "Active")
OwnedAt(n, e, g) == reg.owner = Row(n, e, g)

\* r holds its simulation once a lease passed without an answered persistence heartbeat
\* (LeaseSelfFence; the code holds at the lease less 1 s, a tick here is coarser, so r runs to the
\* full TTL).
RFenced == rquiet >= TTL
Sim(n) == live[n] > 0 /\ (n = M \/ (up /\ ~RFenced))
\* r runs as an epoch the Registry has declared Dead.
Zombie == up /\ (reg.rEp # ep \/ reg.rState = "Dead")
\* A write of r's Dead epoch is refused when it arrives. The World Authority command and the
\* storage call are checked against the sending process (the Gateway's node state check since
\* SE-2366); a voxel entry carries its epoch, since the outbox outlives the process that wrote it.
\* SE-2446 (server.rs admit/ask): with no verdict from the Registry, the storage service goes by
\* the connection's last one, if it said "member" and is younger than StorageGrace.
StorageGraceOpen == st.down /\ st.age >= 0 /\ st.age < StorageGrace
Refused(k) == CASE k = "wa" -> Zombie  \* SE-2366: RouteGlobalMessage, WaOutbox.Fence
                [] k = "voxel" -> VoxelFence
                [] OTHER -> StorageFence /\ Zombie /\ ~StorageGraceOpen

\* r's node row goes Dead. ReconcileUnits in the same pass gives r's unit to a live node; the
\* region has none, so m, at a new unit epoch.
Dead(r) == [r EXCEPT !.rState = "Dead",
                     !.owner = IF @.node = R /\ @.ep = r.rEp THEN Row(M, 1, @.gen + 1) ELSE @]
\* UnitNodeLost for r's unit: its row names an older epoch (r restarted) or a Dead one.
UnitLostR == reg.owner.node = R /\ (reg.owner.ep # reg.rEp \/ reg.rState = "Dead")

-----------------------------------------------------------------------------
(* Clients *)

Cross(c) == (cl[c].via = "main" /\ cl[c].at = R) \/ (cl[c].via = "region" /\ cl[c].at = M)
Gone(c) == [cl[c] EXCEPT !.st = "gone"]
\* Every client on node n loses its session there.
DropAt(n) == [c \in Clients |-> IF cl[c].at = n /\ cl[c].st # "gone" THEN Gone(c) ELSE cl[c]]

-----------------------------------------------------------------------------
(* Time *)

SaveDue == /\ unsaved >= SaveEvery /\ Sim(reg.owner.node)
           /\ (reg.owner.node = M \/ link) /\ ~(reg.owner.node = R /\ Zombie)
BeatDue == link /\ up /\ reg.rEp = ep /\ reg.rState = "Active"
               /\ (reg.lease > 0 \/ reg.win.st = "open")
FrameDue == StallKill > 0 /\ link /\ up /\ reg.rEp = ep /\ reg.rState = "Active" /\ reg.stall > 0
\* The frame heartbeat may wait FrameLag ticks after a return.
FrameUrgent == FrameDue /\ reg.upFor >= FrameLag
\* SE-2509: one heartbeat of r gets through the cut.
LeakDue == ~link /\ up /\ reg.rEp = ep /\ reg.rState = "Active" /\ budget.leaks < MaxLeaks
FenceDue == link /\ Zombie
DetectDue == ~link /\ cutAge >= Detect /\ rhold.st = "none" /\ ~gwLost.on
RelayEndDue == rhold.st = "hold" /\ rhold.age >= Hold
GwEndDue == gwLost.on /\ gwLost.age >= Hold /\ \E c \in Clients : cl[c].via = "region" /\ gwHas[c]
ReconnectDue == link /\ (rhold.st # "none" \/ gwLost.on)
SnapshotDue == snap.pending
MainBackDue == \E c \in Clients : /\ cl[c].via = "main" /\ cl[c].st = "held" /\ cl[c].at = R
                                  /\ (reg.rState = "Dead" \/ (link /\ up /\ reg.rEp = ep))

\* The storage service asks about r's identified connection at every ping (2 s, well inside a
\* tick) while the Registry answers. A cut connection gets no verdict, so its last one ages.
StorageVerdict == IF NodeActive(R, ep) THEN 0 ELSE -1
StoragePingDue == StorageGrace > 0 /\ ~st.down /\ link /\ up /\ st.age # StorageVerdict
ReassignDue == UnitLostR
Urgent == \/ StallDue \/ FrameUrgent \/ ReassignDue \/ StoragePingDue \/ SweepDue
          \/ SaveDue \/ BeatDue \/ FenceDue \/ DetectDue \/ RelayEndDue \/ GwEndDue
          \/ SnapshotDue \/ ReconnectDue \/ MainBackDue

\* A hold the link came back from keeps counting from its start for Quiet; then it is forgotten.
Aged(h) == IF h.back >= Quiet THEN h
           ELSE IF h.back + 1 >= Quiet THEN [h EXCEPT !.age = 0, !.back = Quiet]
           ELSE [h EXCEPT !.age = Min(Hold, @ + 1), !.back = @ + 1]

Tick ==
    /\ ~Urgent
    /\ reg' = [reg EXCEPT
            !.lease = Min(LeaseCap, @ + 1),
            !.sib = IF Skew = 0 \/ link THEN 0 ELSE Min(TTL, @ + 1),
            !.late = IF @ > 0 THEN @ - 1 ELSE 0,
            !.fgv = IF StallKill = 0 THEN @ ELSE Min(StallKill, @ + 1),
            !.upFor = IF FrameLag = 0 \/ ~link THEN 0 ELSE Min(FrameLag, @ + 1),
            !.stall = IF StallKill > 0 THEN Min(StallKill, @ + 1) ELSE 0,
            !.heard = IF StallKill > 0 THEN Min(TTL, @ + 1) ELSE 0,
            !.win.age = IF reg.win.st = "none" THEN @ ELSE Min(Hold, @ + 1),
            !.win.since = IF reg.win.st = "resumed" THEN Min(Quiet, @ + 1) ELSE @]
    /\ unsaved' = IF Sim(reg.owner.node) THEN Min(UnsavedCap, unsaved + 1) ELSE unsaved
    /\ cutAge' = IF link THEN 0 ELSE Min(Detect, cutAge + 1)
    /\ rhold' = IF rhold.st = "hold" THEN [rhold EXCEPT !.age = Min(Hold, @ + 1)]
                ELSE IF rhold.st = "none" THEN Aged(rhold) ELSE rhold
    /\ gwLost' = IF gwLost.on THEN [gwLost EXCEPT !.age = Min(Hold, @ + 1)] ELSE Aged(gwLost)
    /\ st' = [st EXCEPT !.age = IF @ >= 0 THEN Min(StorageGrace, @ + 1) ELSE -1]
    /\ rquiet' = IF up THEN Min(TTL, rquiet + 1) ELSE rquiet
    /\ UNCHANGED <<link, up, ep, live, lost, cl, gwHas, budget, outbox, hist, snap, chr, bodyR>>

-----------------------------------------------------------------------------
(* The link *)

\* A cut starts between ticks, when nothing is due.
Cut ==
    /\ link /\ ~Urgent
    /\ budget.cuts < MaxCuts
    /\ budget' = [budget EXCEPT !.cuts = @ + 1]
    /\ link' = FALSE
    /\ cutAge' = 0
    /\ reg' = [reg EXCEPT !.late = Skew, !.upFor = 0]
    /\ UNCHANGED <<up, ep, live, unsaved, lost, cl, gwHas, rhold, gwLost, outbox, hist,
                   st, snap, uvars>>

Heal ==
    /\ ~link
    /\ link' = TRUE
    /\ cutAge' = 0
    /\ UNCHANGED <<reg, up, ep, live, unsaved, lost, cl, gwHas, rhold, gwLost, budget,
                   outbox, hist, st, snap, uvars>>

\* SE-2508: the other node of r's host gets a heartbeat through after the cut started (on the
\* live world, LINK-HOLD 0.3.64: node-3 was heard 11.5 s after node-2).
Straggler ==
    /\ ~link /\ reg.late > 0 /\ reg.sib > 0
    /\ reg' = [reg EXCEPT !.sib = 0]
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, budget,
                   outbox, hist, st, snap, uvars>>

-----------------------------------------------------------------------------
(* Registry: leases, the link-loss window and the unit row *)

\* ExpireLeases with LinkLossHeld. A lapsed lease opens the window; a cut within Quiet of the
\* last return continues the old window from its first opening. A window that ran out makes the
\* node Dead, and ReconcileUnits gives its unit to m.
Sweep ==
    /\ SweepDue
    /\ LET w == reg.win
           continued == w.st = "resumed" /\ w.since < Quiet
           w1 == IF w.st = "open" THEN w
                 ELSE [st |-> "open",
                       \* opened = the lapse (node.LeaseExpires), which SiblingWait may put back
                       age |-> IF continued THEN w.age ELSE Min(Hold, reg.lease - TTL),
                       since |-> 0, expired |-> FALSE]
       IN  IF w.st # "open" /\ SibLive
              \* another node of the host was heard: r's own failure, no window
              THEN /\ reg' = Dead(reg)
                   /\ hist' = [hist EXCEPT !.earlyDead = @ \/ (~link /\ up)]
           ELSE IF w1.age < Hold
              THEN /\ reg' = [reg EXCEPT !.win = w1]
                   /\ UNCHANGED hist
              ELSE /\ reg' = Dead([reg EXCEPT !.win = [w1 EXCEPT !.expired = TRUE]])
                   /\ hist' = [hist EXCEPT !.windowLost = TRUE]
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, budget,
                   outbox, st, snap, uvars>>

\* What a heartbeat of r does to the window: it resumes an open one. SE-2510: not while the
\* Gateway has lost the region relay (LinkLossHeard, RegionRelayDownSince): the heartbeat leaked.
Heard(w) == IF w.st = "open" /\ ~gwLost.on
               THEN [w EXCEPT !.st = "resumed", !.since = 0] ELSE w

\* The liveness heartbeat (RegistrationHeartbeat) renews the lease, lapsed or not, and closes an
\* open window (LinkLossHeard). It carries the unit report: a node drops a copy of a unit the
\* Registry has as another node's (UnitNodeState.OnDecision). Before SE-2509 it carries no frame.
\* With StallFromHeard it forgives the silence before it (ForgiveFrozenSilence) as the persistence
\* heartbeat does; with FrameOnLiveness it carries r's moved frame and restarts the stall clock.
\* Without a stall clock (StallKill = 0) it stands for both heartbeats, so its answer feeds r's
\* self-fence too.
BeatBody ==
    /\ reg' = [reg EXCEPT !.lease = 0,
                          !.stall = IF FrameOnLiveness \/ (StallFromHeard /\ Forgiven)
                                       THEN 0 ELSE @,
                          !.heard = 0, !.fgv = Fgv,
                          !.win = Heard(@)]
    /\ LET drop == live[R] > 0 /\ ~OwnedAt(R, ep, live[R])
       IN  /\ live' = IF drop THEN [live EXCEPT ![R] = 0] ELSE live
           /\ cl' = IF drop THEN DropAt(R) ELSE cl
    /\ rquiet' = IF StallKill = 0 THEN 0 ELSE rquiet
    /\ UNCHANGED <<link, up, ep, unsaved, lost, gwHas, cutAge, rhold, gwLost, outbox, hist, st,
                   snap, chr, bodyR>>

Beat == BeatDue /\ BeatBody /\ UNCHANGED budget

\* The persistence heartbeat (RegistryLoop) carries the simulation frame. r simulated since its
\* last answered heartbeat (that answer let it run on), so the frame has moved and the stall clock
\* starts again. It renews the lease and closes the window too, and its answer names the lease that
\* r's self-fence counts from.
FrameBody ==
    /\ reg' = [reg EXCEPT !.lease = 0, !.stall = 0, !.heard = 0, !.fgv = Fgv,
                          !.win = Heard(@)]
    /\ rquiet' = 0
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, outbox,
                   hist, st, snap, chr, bodyR>>

FrameBeat == FrameDue /\ FrameBody /\ UNCHANGED budget

\* SE-2509 (LINK-STALL on 0.3.65): one heartbeat of r, the liveness or the frame one, gets
\* through during the cut and is answered. It renews the lease, resumes an open window, and with
\* the rate limit uses up r's one forgiveness for the next StallKill.
Leak ==
    /\ LeakDue
    /\ budget' = [budget EXCEPT !.leaks = @ + 1]
    /\ \/ BeatBody
       \/ StallKill > 0 /\ FrameBody

\* ExpireLeases' stall branch declares r Dead with its lease live. r's frame moves whenever it
\* runs, so every such death of a running r is a cut read as a game-thread stall (SE-2503).
StallSweep ==
    /\ StallDue
    /\ reg' = Dead(reg)
    /\ hist' = [hist EXCEPT !.stallDead = @ \/ up]
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, budget,
                   outbox, st, snap, uvars>>

\* The heartbeat of a Dead epoch is answered 409: the node drops what it holds and exits.
Fence409 ==
    /\ FenceDue
    /\ up' = FALSE
    /\ live' = [live EXCEPT ![R] = 0]
    /\ cl' = DropAt(R)
    \* FenceForRejection drops the WaOutbox (SE-2366); the voxel outbox only with VoxelFence.
    /\ outbox' = {k \in outbox : k = "voxel" /\ ~VoxelFence}
    /\ bodyR' = FALSE
    /\ UNCHANGED <<link, reg, ep, unsaved, lost, gwHas, cutAge, rhold, gwLost, budget,
                   hist, st, snap, rquiet, chr>>

\* A Dead epoch that still runs (behind the cut, or after the return until its 409) has writes
\* waiting: a World Authority command, a voxel edit, a plugin storage record. They stand for what
\* r wrote behind the cut before its self-fence as well; the fences check the epoch when a write
\* arrives, not when it was made. Each waits until the link carries it: WaOutbox and the plugin's
\* storage retry in memory, the voxel outbox in files.
ZombieWork(k) ==
    /\ Zombie /\ live[R] > 0 /\ k \notin outbox
    /\ outbox' = outbox \cup {k}
    /\ UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   budget, hist, st, snap, uvars>>

\* The write reaches the main host. The sender is any process of r: the voxel outbox is on disk
\* and a restart from the same data root sends "entries left from a previous session". The World
\* Authority checks its own generation and the storage service its join token.
ZombieWrite(k) ==
    /\ k \in outbox /\ link /\ up
    /\ outbox' = outbox \ {k}
    /\ hist' = IF Refused(k) THEN hist
               ELSE [hist EXCEPT !.zombieWrote =
                        @ \cup {IF k = "storage" /\ StorageFence /\ StorageGraceOpen
                                   THEN "storage-grace" ELSE k}]
    /\ UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   budget, st, snap, uvars>>

StoragePing ==
    /\ StoragePingDue
    /\ st' = [st EXCEPT !.age = StorageVerdict]
    /\ UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   budget, outbox, hist, snap, uvars>>

\* The Registry does not answer the storage service in time while the Gateway runs on (ask()
\* returns no verdict). Counted with the Gateway restarts, which do the same.
StorageNoVerdict ==
    /\ StorageGrace > 0 /\ ~st.down
    /\ budget.restarts < MaxGwRestarts
    /\ budget' = [budget EXCEPT !.restarts = @ + 1]
    /\ st' = [st EXCEPT !.down = TRUE]
    /\ UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   outbox, hist, snap, uvars>>

\* The Registry answers the storage service again.
StorageBack ==
    /\ st.down
    /\ st' = [st EXCEPT !.down = FALSE]
    /\ UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   budget, outbox, hist, snap, uvars>>

Crash ==
    /\ up
    /\ budget.crashes < MaxCrashes
    /\ budget' = [budget EXCEPT !.crashes = @ + 1]
    /\ up' = FALSE
    /\ live' = [live EXCEPT ![R] = 0]
    /\ cl' = DropAt(R)
    /\ outbox' = outbox \cap {"voxel"}            \* what is in memory dies with the process
    /\ st' = [st EXCEPT !.age = -1]                 \* and so does its storage connection
    /\ bodyR' = FALSE
    /\ UNCHANGED <<link, reg, ep, unsaved, lost, gwHas, cutAge, rhold, gwLost, hist,
                   snap, rquiet, chr>>

\* cluster-hostd starts r again as a spare. Registering needs the Registry; the old epoch is
\* expired on the way. Its unit row is not moved here: the next sweep finds its owner lost
\* (another epoch) and reassigns it (Reassign), to the restarted r first, which is in the lost
\* owner's region. Nothing holds before the first answer that names a lease.
Restart ==
    /\ ~up /\ link
    /\ reg' = [reg EXCEPT !.rEp = reg.rEp + 1, !.rState = "Active", !.lease = 0, !.stall = 0,
                          !.heard = 0, !.fgv = StallKill, !.win = Heard(@)]
    /\ ep' = reg.rEp + 1
    /\ up' = TRUE
    /\ rquiet' = 0
    /\ UNCHANGED <<link, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, budget, outbox,
                   hist, st, snap, chr, bodyR>>

\* SE-2298 (PR 339, StallShield): the Registry's lock was held for half a TTL or more, so the
\* lease sweep runs late. A lease still live at the previous sweep gets a full TTL from now, as
\* after a restart; a lapsed one (the window's included) expires as usual. Counted with the
\* restarts.
GwStall ==
    /\ budget.restarts < MaxGwRestarts
    /\ reg.rState = "Active" /\ ~Lapsed
    /\ budget' = [budget EXCEPT !.restarts = @ + 1]
    /\ reg' = [reg EXCEPT !.lease = 0]
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   outbox, snap, st, hist, uvars>>

\* The Gateway restarts, cleanly or by a crash. Nothing expires for one lease TTL after a start
\* (_expiryHoldUntil), so the leases start fresh. The window is kept: it is in the persisted
\* state (SE-2367), and every change of it is flushed at once (SE-2444), so a crash reloads it
\* as a clean stop leaves it. The new process knows no session and no lost relay: each relay's
\* snapshot ends the sessions it reports.
GwRestart ==
    /\ budget.restarts < MaxGwRestarts
    /\ budget' = [budget EXCEPT !.restarts = @ + 1]
    \* NormalizeState starts the stall clocks again from the boot; no node has been heard yet.
    /\ reg' = [reg EXCEPT !.lease = 0, !.stall = 0, !.heard = TTL, !.fgv = StallKill]
    /\ cl' = [c \in Clients |-> IF cl[c].st = "gone" THEN cl[c] ELSE Gone(c)]
    /\ gwHas' = [c \in Clients |-> FALSE]
    \* SE-2510: the new process has not seen the relay yet; across a cut it counts it as lost
    /\ gwLost' = IF ~link THEN [NoLost EXCEPT !.on = TRUE] ELSE NoLost
    \* The storage service asks the Registry over HTTP: it gets no verdict until StorageBack.
    /\ st' = IF StorageGrace > 0 THEN [st EXCEPT !.down = TRUE] ELSE st
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cutAge, rhold, outbox, hist, snap, uvars>>

\* A save of the owner's copy reaches the Registry (committed before the post is answered).
Save ==
    /\ SaveDue
    /\ unsaved' = 0
    /\ UNCHANGED <<link, reg, up, ep, live, lost, cl, gwHas, cutAge, rhold, gwLost, budget, hist,
                   outbox, st, snap, uvars>>

\* The takeover: the sweep made m the owner; m resumes the unit from the Registry's save.
Recover ==
    /\ reg.owner.node = M
    /\ ~SweepDue
    /\ live[M] = 0
    /\ live' = [live EXCEPT ![M] = reg.owner.gen]
    /\ lost' = Max(lost, unsaved)
    /\ unsaved' = 0
    /\ UNCHANGED <<link, reg, up, ep, cl, gwHas, cutAge, rhold, gwLost, budget, hist,
                   outbox, st, snap, uvars>>

\* A restarted r gets no unit by a claim. The sweep gave it the unit (Reassign), and it resumes
\* from the Registry's save or its host's copy of the same stamp: what was not saved is lost.
RecoverR ==
    /\ reg.owner.node = R /\ reg.owner.ep = ep
    /\ ~SweepDue /\ ~BeatDue
    /\ link /\ up /\ reg.rEp = ep /\ reg.rState = "Active"
    /\ live[R] = 0
    /\ live' = [live EXCEPT ![R] = reg.owner.gen]
    /\ lost' = Max(lost, unsaved)
    /\ unsaved' = 0
    /\ UNCHANGED <<link, reg, up, ep, cl, gwHas, cutAge, rhold, gwLost, budget, hist,
                   outbox, st, snap, uvars>>

\* ReconcileUnits in the sweep after r restarted: the restarted r is in the lost owner's region
\* and comes first; a Dead r leaves m.
Reassign ==
    /\ ReassignDue
    /\ reg' = [reg EXCEPT !.owner = IF reg.rState = "Active" THEN Row(R, reg.rEp, @.gen + 1)
                                                            ELSE Row(M, 1, @.gen + 1)]
    /\ UNCHANGED <<link, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost, budget,
                   hist, outbox, st, snap, uvars>>

\* ResolveCharacterRoute and LoadSavedBody. While the character row's node is not lost (its
\* epoch Active, held by the window or not), a join waits for it. Once it is lost, the join waits
\* character.lostNodeSeconds and loads the body from its CharacterSave on a serving node: m, or a
\* restarted r.
LoadSavedBody(t) ==
    /\ chr.at = R /\ (reg.rEp # chr.ep \/ reg.rState = "Dead")
    /\ t = M \/ (link /\ up /\ reg.rEp = ep /\ reg.rState = "Active")
    /\ chr' = [at |-> t, ep |-> IF t = M THEN 1 ELSE ep]
    /\ bodyR' = (t = R \/ bodyR)
    /\ UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cl, gwHas, cutAge, rhold, gwLost,
                   budget, hist, outbox, st, snap, rquiet>>

-----------------------------------------------------------------------------
(* Relays and sessions *)

SessUnchanged == UNCHANGED <<link, reg, up, ep, live, unsaved, lost, cutAge, budget,
                             outbox, st, uvars>>

\* SE-2417: a loss within Quiet of the window's return continues the Registry's window, so the
\* relay's hold and the Gateway's hold of its sessions end by that window's end, whatever their
\* own hold says. The code ends them ContinuedHoldLead (5 s) before it; here TTL - Detect ticks.
\* (LinkLossContinuation, PushLinkLossContinuation, hold_end in control.rs.)
WindowHoldAge == IF reg.win.st = "resumed" /\ reg.win.since < Quiet
                    THEN Min(Hold, reg.win.age + (TTL - Detect)) ELSE 0

\* The IPC of the region relay and the node links across the cut time out. The relay starts its
\* hold, the Gateway notes the loss, and the clients that cross the cut are held. A loss within
\* Quiet of the return from a hold continues that hold from its start (LinkLossHold.Start,
\* hold_start in control.rs): each side on its own clock, by its own loss and return.
LinkTimeout ==
    /\ DetectDue
    /\ rhold' = [st |-> "hold", back |-> Quiet,
                 age |-> Max(IF rhold.back < Quiet THEN rhold.age ELSE 0, WindowHoldAge)]
    /\ gwLost' = [on |-> TRUE, back |-> Quiet,
                  age |-> Max(IF gwLost.back < Quiet THEN gwLost.age ELSE 0, WindowHoldAge)]
    /\ cl' = [c \in Clients |->
                IF cl[c].st = "play" /\ Cross(c) THEN [cl[c] EXCEPT !.st = "held"] ELSE cl[c]]
    /\ UNCHANGED <<gwHas, hist, snap>>
    /\ SessUnchanged

\* The relay's hold ends without the Gateway: every client is force-reconnected.
RelayHoldEnd ==
    /\ RelayEndDue
    /\ rhold' = [rhold EXCEPT !.st = "over"]
    /\ cl' = [c \in Clients |->
                IF cl[c].via = "region" /\ cl[c].st # "gone" THEN Gone(c) ELSE cl[c]]
    /\ UNCHANGED <<gwHas, gwLost, hist, snap>>
    /\ SessUnchanged

DropRegionSessions == gwHas' = [c \in Clients |-> gwHas[c] /\ cl[c].via # "region"]

\* EndRegionHold: the Gateway's hold of the relay's sessions ends.
GwHoldEnd ==
    /\ GwEndDue
    /\ DropRegionSessions
    /\ UNCHANGED <<cl, rhold, gwLost, hist, snap>>
    /\ SessUnchanged

\* The IPC is back: SessionsSnapshot and OnSessionsSnapshot. A hold that had not run out is
\* remembered for Quiet (back = 0); one that had run out is forgotten (hold_until is None at
\* Ready, LostAtTicks was zeroed by the sweep). A session the Gateway no longer knows is ended on
\* the relay; a session the relay lost is removed on the Gateway. A kept client of a main-host
\* node is attached again (SE-2330: OnRegionLinkState clears its old attachment).
Reconnect ==
    /\ ReconnectDue /\ ~snap.pending
    /\ snap' = [pending |-> TRUE, fresh |-> {},
                inHold |-> rhold.st = "hold" /\ gwLost.age < Hold /\ ~hist.windowLost]
    /\ rhold' = IF Quiet > 0 /\ rhold.st = "hold"
                   THEN [st |-> "none", age |-> rhold.age, back |-> 0] ELSE NoHold
    /\ gwLost' = IF Quiet > 0 /\ gwLost.on /\ gwLost.age < Hold
                    THEN [on |-> FALSE, age |-> gwLost.age, back |-> 0] ELSE NoLost
    /\ UNCHANGED <<cl, gwHas, hist>>
    /\ SessUnchanged

\* OnSessionsSnapshot reconciles the relay's list, which it made at Ready. A client that joined
\* through the new connection in between (SE-2478: the data plane forwarded its join while the
\* control thread sent the snapshot) is not on it; without SnapshotByConnection the Gateway
\* removes it as unlisted and the relay then ends it.
Snapshot ==
    /\ snap.pending
    /\ LET skip == IF SnapshotByConnection THEN snap.fresh ELSE {} IN
       /\ cl' = [c \in Clients |->
                   IF cl[c].via # "region" \/ cl[c].st = "gone" \/ c \in skip THEN cl[c]
                   ELSE IF ~gwHas[c] \/ c \in snap.fresh THEN Gone(c)
                   ELSE IF cl[c].st = "held" THEN [cl[c] EXCEPT !.st = "play"]
                   ELSE cl[c]]
       /\ gwHas' = [c \in Clients |->
                      gwHas[c] /\ ~(cl[c].via = "region" /\ cl[c].st = "gone")
                      /\ (c \in snap.fresh => c \in skip)]
       /\ hist' = [hist EXCEPT
                     !.dropped = @ \/
                        (/\ snap.inHold
                         /\ \E c \in Clients :
                               cl[c].via = "region" /\ cl[c].st # "gone" /\ ~gwHas[c]),
                     !.joinDropped = @ \/ (snap.fresh \ skip # {})]
    /\ snap' = [pending |-> FALSE, fresh |-> {}, inHold |-> FALSE]
    /\ UNCHANGED <<rhold, gwLost>>
    /\ SessUnchanged

\* HoldForLinkLoss for a main-relay client of r: the link's return attaches it again, the node
\* declared Dead reconnects it.
MainBack ==
    /\ \E c \in Clients :
          /\ cl[c].via = "main" /\ cl[c].st = "held" /\ cl[c].at = R
          /\ IF reg.rState = "Dead"
                THEN cl' = [cl EXCEPT ![c] = Gone(c)]
                ELSE /\ link /\ up /\ reg.rEp = ep
                     /\ cl' = [cl EXCEPT ![c].st = "play"]
    /\ UNCHANGED <<gwHas, rhold, gwLost, hist, snap>>
    /\ SessUnchanged

\* A disconnected client joins again, through the main relay or a connected region relay, and
\* is routed to the unit's owner.
Rejoin(c, via) ==
    LET n == reg.owner.node
    IN  /\ cl[c].st = "gone"
        /\ Sim(n) /\ ~SweepDue
        /\ via = "region" => (rhold.st = "none" /\ ~gwLost.on /\ link)
        /\ link \/ (via = "main" /\ n = M)
        /\ cl' = [cl EXCEPT ![c] = [st |-> "play", at |-> n, via |-> via]]
        /\ gwHas' = [gwHas EXCEPT ![c] = TRUE]
        /\ snap' = IF snap.pending /\ via = "region" THEN [snap EXCEPT !.fresh = @ \cup {c}]
                   ELSE snap
        /\ UNCHANGED <<rhold, gwLost, hist>>
        /\ SessUnchanged

-----------------------------------------------------------------------------

Init ==
    \E o \in Nodes :
        /\ link = TRUE
        /\ reg = [owner |-> Row(o, 1, 1), rEp |-> 1, rState |-> "Active", lease |-> 0,
                  stall |-> 0, heard |-> 0, sib |-> 0, late |-> 0, fgv |-> StallKill,
                  upFor |-> FrameLag, win |-> NoWin]
        /\ up = TRUE
        /\ ep = 1
        /\ live = [n \in Nodes |-> IF n = o THEN 1 ELSE 0]
        /\ unsaved = 0
        /\ lost = 0
        /\ cl = [c \in Clients |-> [st |-> "play", at |-> o,
                                    via |-> IF c = "cm" THEN "main" ELSE "region"]]
        /\ gwHas = [c \in Clients |-> TRUE]
        /\ cutAge = 0
        /\ rhold = NoHold
        /\ gwLost = NoLost
        /\ budget = [cuts |-> 0, crashes |-> 0, restarts |-> 0, leaks |-> 0]
        /\ outbox = {}
        /\ snap = [pending |-> FALSE, fresh |-> {}, inHold |-> FALSE]
        /\ st = [down |-> FALSE, age |-> IF StorageGrace > 0 THEN 0 ELSE -1]
        /\ hist = [dropped |-> FALSE, zombieWrote |-> {}, windowLost |-> FALSE,
                   joinDropped |-> FALSE, stallDead |-> FALSE, earlyDead |-> FALSE]
        /\ rquiet = 0
        /\ chr = [at |-> R, ep |-> 1]
        /\ bodyR = TRUE

Sessions == LinkTimeout \/ RelayHoldEnd \/ GwHoldEnd \/ Reconnect \/ Snapshot \/ MainBack
RejoinAny == \E c \in Clients, via \in {"main", "region"} : Rejoin(c, via)
Zombies == \E k \in Writes : ZombieWork(k) \/ ZombieWrite(k)
Storage == StoragePing \/ StorageNoVerdict \/ StorageBack

Next == \/ Tick \/ Cut \/ Straggler \/ Leak \/ Heal
        \/ Sweep \/ Beat \/ FrameBeat \/ StallSweep \/ Fence409 \/ Zombies \/ Storage
        \/ Crash \/ Restart \/ GwRestart \/ GwStall
        \/ Save \/ Recover \/ RecoverR \/ Reassign \/ (\E t \in Nodes : LoadSavedBody(t))
        \/ Sessions \/ RejoinAny

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself. The link comes back by itself too (Heal); cuts, crashes
\* and Gateway restarts are bounded and carry no fairness.
Fairness ==
    /\ WF_vars(Tick) /\ WF_vars(StoragePing) /\ WF_vars(StorageBack)
    /\ WF_vars(Heal) /\ WF_vars(Sweep) /\ WF_vars(Beat) /\ WF_vars(Fence409)
    /\ WF_vars(StallSweep) /\ WF_vars(FrameBeat)
    /\ WF_vars(Restart) /\ WF_vars(Save) /\ WF_vars(Recover) /\ WF_vars(Reassign)
    /\ WF_vars(LinkTimeout) /\ WF_vars(RelayHoldEnd) /\ WF_vars(GwHoldEnd)
    /\ WF_vars(Reconnect) /\ WF_vars(Snapshot) /\ WF_vars(MainBack) /\ SF_vars(RejoinAny)
    \* r's resume of a unit the sweep gave it is a step of its own here, between two heartbeats
    \* (~BeatDue); in the code it runs beside them. Strong fairness lets the heartbeats go on.
    /\ SF_vars(RecoverR)

FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ link \in BOOLEAN /\ up \in BOOLEAN /\ ep \in Nat
    /\ reg.owner.node \in Nodes /\ reg.owner.gen \in Nat
    /\ reg.rState \in {"Active", "Dead"} /\ reg.lease \in 0..LeaseCap
    /\ reg.sib \in 0..TTL /\ reg.late \in 0..Skew
    /\ reg.fgv \in 0..StallKill /\ reg.upFor \in 0..FrameLag
    /\ reg.stall \in 0..StallKill /\ reg.heard \in 0..TTL
    /\ reg.win.st \in {"none", "open", "resumed"} /\ reg.win.age \in 0..Hold
    /\ reg.win.since \in 0..Quiet
    /\ live \in [Nodes -> Nat]
    /\ unsaved \in 0..UnsavedCap /\ lost \in 0..UnsavedCap
    /\ \A c \in Clients : /\ cl[c].st \in {"play", "held", "gone"} /\ cl[c].at \in Nodes
                          /\ cl[c].via \in {"main", "region"}
    /\ gwHas \in [Clients -> BOOLEAN]
    /\ rhold.st \in {"none", "hold", "over"} /\ gwLost.on \in BOOLEAN
    /\ outbox \subseteq Writes /\ hist.zombieWrote \subseteq Writes \cup {"storage-grace"}
    /\ snap.pending \in BOOLEAN /\ snap.inHold \in BOOLEAN /\ snap.fresh \subseteq Clients
    /\ st.down \in BOOLEAN /\ st.age \in -1..StorageGrace
    /\ rquiet \in 0..TTL /\ chr.at \in Nodes /\ bodyR \in BOOLEAN

\* S1: never two simulating copies of the unit, a Dead epoch's included: r's self-fence stops it
\* a lease after its last answered heartbeat, long before its window runs out.
UnitOneSimulating == ~(Sim(M) /\ Sim(R))

\* S2: no client plays on a region node whose epoch the Registry has declared Dead, behind the
\* cut. (With the link up the 409 is due at once: Fence409 is urgent.)
NoClientOnZombie ==
    \A c \in Clients : ~(cl[c].st = "play" /\ cl[c].at = R /\ Zombie /\ live[R] > 0 /\ ~link)

\* S3: nothing a Dead epoch sends after the takeover is accepted: no World Authority command,
\* no voxel edit, no plugin storage record of a rolled-back timeline.
NoZombieWrite == hist.zombieWrote = {}
\* S3a: SE-2446's stated bound: the only write of a Dead epoch is a storage write the service
\* admitted on the connection's last "member" verdict, while the Registry gave none, within
\* StorageGrace.
ZombieWriteInGrace == hist.zombieWrote \subseteq {"storage-grace"}

\* S4: a client held through a cut that ends inside every hold is not dropped at the return.
KeptInsideHold == ~hist.dropped

\* S5: a takeover loses at most what r simulated after its last save reached the Registry: the
\* save interval and one lease to its self-fence, one more lease per heartbeat that leaked and was
\* answered.
UnitRollbackBound == lost <= SaveEvery + (1 + budget.leaks) * TTL

\* S6: a node that is not a Dead epoch simulates only the unit epoch the Registry has as its own.
NoStaleCopy == \A n \in Nodes : (Sim(n) /\ ~(n = R /\ Zombie))
                                    => OwnedAt(n, IF n = M THEN 1 ELSE ep, live[n])

\* S7 (SE-2478): a client that joined through a region relay as it reconnected keeps its session.
JoinSurvivesSnapshot == ~hist.joinDropped

\* S8 (SE-2503): a node that runs is not declared Dead as stalled. Its silence behind a cut is the
\* link's, not its game thread's.
NoStallFromCut == ~hist.stallDead
\* S9 (SE-2508): a region node that is up is not declared Dead during a cut before its host's
\* window could decide: no other node of the host keeps being heard while the link is down.
NoDeadBeforeWindow == ~hist.earlyDead
\* S10 (SE-2509): both in one. r is up all the time, so whatever its host's link does (cuts,
\* heartbeats of r or another node getting through in any order, the frame heartbeat late after a
\* return), r is never declared Dead because of it, not by the stall branch (S8), not for another
\* node heard (S9). Only a window that runs out may end it.
NoDeathFromCut == ~hist.stallDead /\ ~hist.earlyDead

\* S11: while r was never declared Dead (its first epoch is still Active), the unit stays at its
\* first unit epoch and nothing is lost: a return inside the window keeps everything.
UnitReturnKeeps == (reg.rEp = 1 /\ reg.rState = "Active") => (lost = 0 /\ reg.owner.gen = 1)
\* S12: the body is live on one node at most: never on m (loaded from its save) while r's process
\* still holds it and runs unfenced.
BodyLiveR == bodyR /\ up /\ ~RFenced
OneLiveBody == ~(BodyLiveR /\ chr.at = M)
\* S13: a body is loaded from its save only once its node is lost, never inside the window.
BodyWaitsInWindow == chr.at = M => (reg.rState = "Dead" \/ reg.rEp > 1)

\* L1: every window closes, by a return or by running out.
WindowCloses == Held ~> ~Held
\* L2: the region tier's link-loss pause ends.
BalancingResumes == Paused ~> ~Paused
\* L3: a held session is attached again or reconnected, and a reconnected client plays again.
SessionsSettle == \A c \in Clients : (cl[c].st # "play") ~> (cl[c].st = "play")
\* L4: a Dead epoch that still runs is fenced.
ZombieFenced == Zombie ~> ~Zombie
\* L5: the unit ends up simulated on exactly the node the Registry has as its owner.
Settles == <>[](/\ Sim(reg.owner.node)
                /\ \A n \in Nodes : Sim(n) => n = reg.owner.node
                /\ \A c \in Clients : cl[c].st = "play" /\ cl[c].at = reg.owner.node)
=============================================================================
