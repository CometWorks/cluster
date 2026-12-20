--------------------------- MODULE RegionLinkLoss ---------------------------
(***************************************************************************)
(* Multi-region link loss: a main host (Gateway, Registry, World           *)
(* Authority, main relay, node m) and a region host (region relay, node r) *)
(* joined by a link that can be cut and restored at any time. One          *)
(* partition, one client on each relay.                                    *)
(*                                                                         *)
(* The model has a clock. Every timer of the hold is a small counter that  *)
(* Tick advances: the node lease, the Registry's link-loss window, the     *)
(* region relay's IPC hold, the Gateway's hold of that relay's sessions    *)
(* and the cap on a held handover source. Tick                             *)
(* waits for every step that is due (Urgent), so the timers fire in the    *)
(* order of their lengths and ties are explored both ways.                 *)
(*                                                                         *)
(* README.md maps the state and the actions to Plan/MultiRegion.md and to  *)
(* the code of the multi-region stack (se-2189-multi-region-integration at *)
(* cedcd24, checked again at 22ce5e3) with the SE-2417 fix on top. A      *)
(* switch is a fix in that code or a proposed one (see README.md); FALSE   *)
(* gives the code without that fix. The fixes of SE-2235, SE-2330, SE-2362 *)
(* and SE-2364 to SE-2367 have no switch: the model has them.              *)
(*                                                                         *)
(* With Units (SE-2943) r's thing is a unit row instead of a partition: it *)
(* lives on r's lease, the sweep that declares r Dead gives it to m, which *)
(* resumes it from the Registry's save, and r holds its simulation once   *)
(* its heartbeat went unanswered for a lease (the self-fence, SE-2340).    *)
(* The client of the region relay has its character row: a body alone on  *)
(* r, loaded from its save on a serving node once r is lost.               *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, TLC

CONSTANTS
    TTL,            \* node lease, in ticks
    Hold,           \* regionLink.holdSeconds: Registry window, relay hold, Gateway relay hold
    Quiet,          \* LinkLossQuiet: a cut this soon after a return continues the window
    Detect,         \* IPC and node link liveness: a cut is noticed after this many ticks
    SaveEvery,      \* a save reaches the main host at least this often while it can
    PersistEvery,   \* PersistInterval: a Registry change reaches its state file within this
    MaxCuts,        \* link cuts in one behavior
    MaxTransfers,   \* handovers the Gateway may begin
    MaxCrashes,     \* crashes of the region node
    MaxGwRestarts,  \* Gateway restarts
    WindowCommitPoint,  \* Proposed (finding F6), FALSE in the code: opening, resuming and
                        \* expiring the window flush the Registry's state at once.
    VoxelFence,         \* Proposed (finding F7), FALSE in the code: a Dead epoch's voxel
                        \* journal entries are refused and its voxel outbox is dropped.
    StorageFence,       \* SE-2446 (PR 279): the storage service refuses a Dead epoch's writes.
    SnapshotByConnection, \* SE-2478 (on PR 288's branch, not in this tree): a sessions snapshot
                          \* reconciles only sessions that joined on an earlier relay connection.
    StorageGrace,       \* SE-2446: while the Registry gives no verdict, the storage service admits
                        \* a write if the connection's last verdict was "member" and is younger
                        \* than this many ticks (lease time less one ping). 0: no write without a verdict.
    StallKill,          \* SimulationStallKill in ticks: the sweep ends a node whose last
                        \* frame report is this old. 0: the stall clock is not modeled.
    StallFromHeard,     \* SE-2503 (PR 371): the stall clock counts only while heartbeats arrive. A
                        \* heartbeat after half a TTL of silence forgives it, and the stall
                        \* branch skips a node not heard for half a TTL. FALSE: only the
                        \* frame heartbeat forgives, only a lapsed lease's silence.
    Skew,               \* SE-2508: a second node of r's host is still heard this many ticks into
                        \* a cut (one import busy, the other not). 0: no second node modeled.
    SiblingWait,        \* SE-2508 (PR 372): a lapsed lease whose host still had a node heard in
                        \* the last half TTL waits one more TTL for the window decision. FALSE: it
                        \* is the node's own failure at once.
    FrameOnLiveness,    \* SE-2509 (PR 373): the liveness heartbeat carries the simulation frame too, so
                        \* any heartbeat of a running r shows its frame moved. FALSE (0.3.63 to
                        \* 0.3.65): only the persistence heartbeat carries it.
    FrameLag,           \* after a return the frame heartbeat may come this many ticks after the
                        \* liveness one (its loop sat in a request timeout). 0: at once.
    MaxLeaks,           \* heartbeats of r (liveness or frame) that get through during a cut
    Units,              \* SE-2943: r owns a unit row (partitions.enabled false), see the header
    RelayReturn         \* SE-2510: a heartbeat resumes the window only while the Gateway has the
                        \* region relay connected: during a cut it leaked, the link is not back. FALSE:
                        \* every heartbeat resumes it, and the lapse after a leak, past Quiet, opens a
                        \* new window.

ASSUME /\ TTL \in Nat \ {0} /\ Detect <= TTL /\ Hold \in Nat \ {0} /\ Quiet \in Nat /\ Detect \in Nat \ {0}
       /\ SaveEvery \in Nat \ {0} /\ PersistEvery \in Nat \ {0}
       /\ MaxCuts \in Nat /\ MaxTransfers \in Nat /\ MaxCrashes \in Nat /\ MaxGwRestarts \in Nat
       /\ WindowCommitPoint \in BOOLEAN /\ VoxelFence \in BOOLEAN /\ StorageFence \in BOOLEAN
       /\ StorageGrace \in Nat /\ SnapshotByConnection \in BOOLEAN
       /\ StallKill \in Nat /\ (StallKill = 0 \/ StallKill > TTL) /\ StallFromHeard \in BOOLEAN
       /\ Skew \in Nat /\ SiblingWait \in BOOLEAN /\ FrameOnLiveness \in BOOLEAN
       /\ FrameLag \in Nat /\ MaxLeaks \in Nat /\ RelayReturn \in BOOLEAN /\ Units \in BOOLEAN

VARIABLES
    link,       \* the link between the hosts is up
    reg,        \* the Registry: ownership row, r's node row and lease age, window, handover record,
                \* the age of r's last frame report (stall) and of its last heartbeat (heard)
    up,         \* r's process runs
    ep,         \* epoch of r's current incarnation
    live,       \* node -> generation at which it holds the partition, 0 if it does not
    frozen,     \* node -> it is the captured source of the handover
    staged,     \* node -> its copy as the handover's target: none, imported, discarded
    gw,         \* phase of the Gateway's handover flow
    body,       \* the import call with the body is in flight to the target
    held,       \* source-held: the frozen source waits for a target that cannot be reached
    unsaved,    \* ticks the owner simulated since a save reached the main host
    lost,       \* history: the largest unsaved a takeover from saves threw away
    cl,         \* client -> session: play, held or gone; the node; the relay
    gwHas,      \* client -> the Gateway knows its session
    cutAge,     \* ticks since the link went down
    rhold,      \* the region relay's IPC hold: none, hold (with its age), over; and the ticks
                \* since it came back from a hold (back; Quiet when there is none to continue)
    gwLost,     \* the Gateway's view of the region relay's IPC: lost, for how long, and back
    budget,     \* failures used: cuts, transfers, crashes, Gateway restarts
    winDisk,    \* the window as the Registry's state file has it (ages kept like reg.win's,
                \* since the file holds absolute times)
    flushAge,   \* ticks the state file has differed from reg.win
    outbox,     \* writes r made as a Dead epoch that wait to be sent: wa, voxel, storage
    snap,       \* the region relay's sessions snapshot: sent at Ready, not yet reconciled
                \* (pending), whether it ends a hold that had not run out (inHold), and the
                \* clients that joined through the new connection meanwhile (fresh)
    st,         \* the storage service: Registry unreachable (down), and the age of r's
                \* connection's last "member" verdict (-1: none)
    hist,       \* history flags that the properties read
    rquiet,     \* Units: ticks since r's last answered heartbeat (its self-fence clock)
    chr,        \* Units: the character row of the region client's body: the node and epoch
    bodyR       \* Units: r's process holds that body

vars == <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
          cutAge, rhold, gwLost, budget, winDisk, flushAge, outbox, snap, st, hist, rquiet, chr, bodyR>>
diskVars == <<winDisk, flushAge>>
uvars == <<rquiet, chr, bodyR>>

M == "m"
R == "r"
None == "none"
Nodes == {M, R}
Clients == {"cm", "cr"}
\* What a node writes to the main host outside the heartbeat: World Authority commands (WaOutbox),
\* voxel journal entries (VoxelJournalService outbox) and plugin shared data (StorageClient).
Writes == {"wa", "voxel", "storage"}

Max(a, b) == IF a >= b THEN a ELSE b
Min(a, b) == IF a <= b THEN a ELSE b
Cap == Max(Hold, TTL)                       \* held-source cap: max(lease TTL, HeldSourceFloor)
UnsavedCap == SaveEvery + (2 + MaxLeaks) * (TTL + Hold) + Hold + Skew + 3

NoRec == [state |-> "None", src |-> None, dst |-> None, srcEp |-> 0, dstEp |-> 0, gen |-> 0,
          claimed |-> FALSE, fenced |-> FALSE]
NoWin == [st |-> "none", age |-> 0, since |-> 0, expired |-> FALSE]
NoHold == [st |-> "none", age |-> 0, back |-> Quiet]
NoLost == [on |-> FALSE, age |-> 0, back |-> Quiet]
Row(n, e, g) == [node |-> n, ep |-> e, gen |-> g]

-----------------------------------------------------------------------------
(* Registry reads *)

Lapsed == reg.lease >= TTL
\* The lease counts on for a TTL after it lapsed when a second node is modeled (SiblingWait's bound).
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
StallDue == /\ StallKill > 0 /\ reg.rState = "Active" /\ ~Lapsed /\ reg.stall >= StallKill /\ ~Held
            /\ StallFromHeard => 2 * reg.heard < TTL
\* ForgiveFrozenSilence: the silence before this heartbeat is forgiven.
\* Once per StallKill (reg.fgv: ticks since the last forgiveness), so a process that keeps freezing
\* whole still accrues stall time.
Forgiven == IF StallFromHeard THEN 2 * reg.heard >= TTL /\ reg.fgv >= StallKill ELSE Lapsed
\* The rate limit's stamp after a heartbeat.
Fgv == IF StallKill > 0 /\ StallFromHeard /\ Forgiven THEN 0 ELSE reg.fgv
\* LinkLossPause: balancing is paused while the window holds and for Quiet after a return.
Paused == Held \/ (reg.win.st = "resumed" /\ reg.win.since < Quiet)

EpochOf(n) == IF n = M THEN 1 ELSE reg.rEp
NodeActive(n, e) == n = M \/ (reg.rEp = e /\ reg.rState = "Active")
\* HasLiveNode: a held lease counts as live.
NodeLive(n, e) == n = M \/ (reg.rEp = e /\ reg.rState = "Active" /\ (~Lapsed \/ Held))
OwnedAt(n, e, g) == reg.owner = Row(n, e, g)

\* A call to incarnation e of node n is answered.
Reach(n, e) == n = M \/ (link /\ up /\ ep = e)
\* Units: r holds its simulation once a lease passed without an answered heartbeat (LeaseSelfFence;
\* the code holds at the lease less 1 s, a tick here is coarser, so r runs to the full TTL).
RFenced == Units /\ rquiet >= TTL
Sim(n) == live[n] > 0 /\ ~frozen[n] /\ (n = M \/ (up /\ ~RFenced))
\* r runs as an epoch the Registry has declared Dead.
Zombie == up /\ (reg.rEp # ep \/ reg.rState = "Dead")
\* A write of r's Dead epoch is refused when it arrives. The World Authority command and the storage
\* call are checked against the sending process (the Gateway's node state check since SE-2366); a
\* voxel entry would carry its epoch, since the outbox outlives the process that wrote it.
\* SE-2446 (server.rs admit/ask): with no verdict from the Registry, the storage service goes by the
\* connection's last one, if it said "member" and is younger than StorageGrace.
StorageGraceOpen == st.down /\ st.age >= 0 /\ st.age < StorageGrace
Refused(k) == CASE k = "wa" -> Zombie  \* SE-2366: RouteGlobalMessage, WaOutbox.Fence
                [] k = "voxel" -> VoxelFence
                [] OTHER -> StorageFence /\ Zombie /\ ~StorageGraceOpen

\* The node row of r goes Dead; a partition it owns is released at the next generation. Units:
\* ReconcileUnits in the same pass gives the unit to a live node; the region has none, so m.
Dead(r) == [r EXCEPT !.rState = "Dead",
                     !.owner = IF @.node = R /\ @.ep = r.rEp
                                  THEN IF Units THEN Row(M, 1, @.gen + 1) ELSE Row(None, 0, @.gen + 1)
                                  ELSE @]
\* Units: UnitNodeLost for a unit of r: its row names an older epoch (r restarted) or a Dead one.
UnitLostR == Units /\ reg.owner.node = R /\ (reg.owner.ep # reg.rEp \/ reg.rState = "Dead")

-----------------------------------------------------------------------------
(* Clients *)

Cross(c) == (cl[c].via = "main" /\ cl[c].at = R) \/ (cl[c].via = "region" /\ cl[c].at = M)
Gone(c) == [cl[c] EXCEPT !.st = "gone"]
\* Every client on node n loses its session there.
DropAt(n) == [c \in Clients |-> IF cl[c].at = n /\ cl[c].st # "gone" THEN Gone(c) ELSE cl[c]]
\* The clients of source s follow the partition to d where their relay reaches it.
Switch(s, d) ==
    [c \in Clients |->
        IF cl[c].at = s /\ cl[c].st # "gone"
           THEN IF link \/ (cl[c].via = "main" /\ d = M) \/ (cl[c].via = "region" /\ d = R)
                   THEN [cl[c] EXCEPT !.at = d, !.st = "play"] ELSE Gone(c)
           ELSE cl[c]]

-----------------------------------------------------------------------------
(* Time *)

SaveDue == /\ unsaved >= SaveEvery /\ reg.owner.node # None /\ Sim(reg.owner.node)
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
\* The cap waits while the target's host is inside its window (SE-2365, LinkLossHolds).
CapDue == /\ held.on /\ held.age >= Cap /\ gw = "Idle" /\ reg.rec.state = "Begun"
          /\ ~Held
          /\ reg.rec.dst = R /\ reg.rec.claimed /\ ~reg.rec.fenced
          /\ ~Reach(R, reg.rec.dstEp) /\ NodeLive(R, reg.rec.dstEp)

\* A reconciliation pass can act: neither side is unreachable with a live or held lease.
ReconcileDue ==
    LET r == reg.rec
    IN  /\ gw = "Idle" /\ ~SweepDue
        /\ r.state \in {"Begun", "Committed"}
        /\ ~(~Reach(r.src, r.srcEp) /\ NodeLive(r.src, r.srcEp))
        /\ ~(~Reach(r.dst, r.dstEp) /\ NodeLive(r.dst, r.dstEp))

\* The storage service asks about r's identified connection at every ping (2 s, well inside a
\* tick) while the Registry answers. A cut connection gets no verdict, so its last one ages.
StorageVerdict == IF NodeActive(R, ep) THEN 0 ELSE -1
StoragePingDue == StorageGrace > 0 /\ ~st.down /\ link /\ up /\ st.age # StorageVerdict
FlushDue == winDisk # reg.win /\ flushAge >= PersistEvery
ReassignDue == UnitLostR
Urgent == \/ StallDue \/ FrameUrgent \/ ReassignDue
          \/ FlushDue \/ StoragePingDue \/ SweepDue \/ ReconcileDue \/ SaveDue \/ BeatDue \/ FenceDue \/ DetectDue \/ RelayEndDue \/ GwEndDue
          \/ SnapshotDue \/ ReconnectDue \/ MainBackDue \/ CapDue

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
    /\ held' = IF held.on THEN [held EXCEPT !.age = Min(Cap, @ + 1)] ELSE held
    /\ unsaved' = IF reg.owner.node # None /\ Sim(reg.owner.node)
                     THEN Min(UnsavedCap, unsaved + 1) ELSE unsaved
    /\ cutAge' = IF link THEN 0 ELSE Min(Detect, cutAge + 1)
    /\ rhold' = IF rhold.st = "hold" THEN [rhold EXCEPT !.age = Min(Hold, @ + 1)]
                ELSE IF rhold.st = "none" THEN Aged(rhold) ELSE rhold
    /\ gwLost' = IF gwLost.on THEN [gwLost EXCEPT !.age = Min(Hold, @ + 1)] ELSE Aged(gwLost)
    /\ winDisk' = [winDisk EXCEPT
            !.age = IF winDisk.st = "none" THEN @ ELSE Min(Hold, @ + 1),
            !.since = IF winDisk.st = "resumed" THEN Min(Quiet, @ + 1) ELSE @]
    /\ flushAge' = IF winDisk # reg.win THEN Min(PersistEvery, flushAge + 1) ELSE 0
    /\ st' = [st EXCEPT !.age = IF @ >= 0 THEN Min(StorageGrace, @ + 1) ELSE -1]
    /\ rquiet' = IF Units /\ up THEN Min(TTL, rquiet + 1) ELSE rquiet
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, lost, cl, gwHas, budget, outbox,
                   hist, snap, chr, bodyR>>

\* The coalesced flush of the Registry's state (Persist marks it dirty, FlushState writes it).
Flush ==
    /\ winDisk # reg.win
    /\ winDisk' = reg.win
    /\ flushAge' = 0
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, budget, outbox, hist, st, snap, uvars>>

\* A change of the window: written at once with WindowCommitPoint, else by the next Flush.
WindowWritten == /\ winDisk' = IF WindowCommitPoint THEN reg'.win ELSE winDisk
                 /\ flushAge' = IF WindowCommitPoint THEN 0 ELSE flushAge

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
    /\ UNCHANGED <<up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   rhold, gwLost, diskVars, outbox, hist, st, snap, uvars>>

Heal ==
    /\ ~link
    /\ link' = TRUE
    /\ cutAge' = 0
    /\ UNCHANGED <<reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   rhold, gwLost, budget, diskVars, outbox, hist, st, snap, uvars>>

\* SE-2508: the other node of r's host gets a heartbeat through after the cut started (on the
\* live world, LINK-HOLD 0.3.64: node-3 was heard 11.5 s after node-2, the import target).
Straggler ==
    /\ ~link /\ reg.late > 0 /\ reg.sib > 0
    /\ reg' = [reg EXCEPT !.sib = 0]
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, budget, diskVars, outbox, hist, st, snap, uvars>>

-----------------------------------------------------------------------------
(* Registry: leases and the link-loss window *)

\* ExpireLeases with LinkLossHeld. A lapsed lease opens the window; a cut within Quiet of the
\* last return continues the old window from its first opening. A window that ran out makes the
\* node Dead and releases its partition.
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
                   /\ UNCHANGED <<st, snap, uvars>>
           ELSE IF w1.age < Hold
              THEN /\ reg' = [reg EXCEPT !.win = w1]
                   /\ UNCHANGED <<hist, st, snap, uvars>>
              ELSE /\ reg' = Dead([reg EXCEPT !.win = [w1 EXCEPT !.expired = TRUE]])
                   /\ hist' = [hist EXCEPT !.windowLost = TRUE]
    /\ WindowWritten
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, budget, outbox, st, snap, uvars>>

\* What a heartbeat of r does to the window: it resumes an open one. SE-2510: not while the Gateway
\* has lost the region relay (LinkLossHeard, relay.DownSinceTicks): the heartbeat leaked.
Heard(w) == IF w.st = "open" /\ ~(RelayReturn /\ gwLost.on)
               THEN [w EXCEPT !.st = "resumed", !.since = 0] ELSE w

\* An accepted heartbeat renews the lease, lapsed or not, and closes an open window
\* (LinkLossHeard). The node closes a copy the Registry no longer has as its own. This is the
\* liveness heartbeat (RegistrationHeartbeat): before SE-2509 it carries no frame. With StallFromHeard
\* it forgives the silence before it (ForgiveFrozenSilence) as the persistence heartbeat does; with
\* FrameOnLiveness it carries r's moved frame and restarts the stall clock.
BeatBody ==
    /\ reg' = [reg EXCEPT !.lease = 0,
                          !.stall = IF FrameOnLiveness \/ (StallFromHeard /\ Forgiven) THEN 0 ELSE @,
                          !.heard = 0, !.fgv = Fgv,
                          !.win = Heard(@)]
    /\ LET purge == live[R] > 0 /\ ~frozen[R] /\ ~OwnedAt(R, ep, live[R])
       IN  /\ live' = IF purge THEN [live EXCEPT ![R] = 0] ELSE live
           /\ cl' = IF purge THEN DropAt(R) ELSE cl
    /\ WindowWritten
    /\ rquiet' = 0
    /\ UNCHANGED <<link, up, ep, frozen, staged, gw, body, held, unsaved, lost, gwHas,
                   cutAge, rhold, gwLost, outbox, hist, st, snap, chr, bodyR>>

Beat == BeatDue /\ BeatBody /\ UNCHANGED budget

\* The persistence heartbeat (PartitionPersistence) carries the simulation frame: r simulates all
\* the time it runs, so the frame has moved and the stall clock starts again. It renews the lease
\* and closes the window too.
FrameBody ==
    /\ reg' = [reg EXCEPT !.lease = 0, !.stall = 0, !.heard = 0, !.fgv = Fgv,
                          !.win = Heard(@)]
    /\ WindowWritten
    /\ rquiet' = 0
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, outbox, hist, st, snap, chr, bodyR>>

FrameBeat == FrameDue /\ FrameBody /\ UNCHANGED budget

\* SE-2509 (LINK-STALL on 0.3.65): one heartbeat of r, the liveness or the frame one, gets through
\* during the cut. It renews the lease, resumes an open window, and with the rate limit uses up
\* r's one forgiveness for the next StallKill.
Leak ==
    /\ LeakDue
    /\ budget' = [budget EXCEPT !.leaks = @ + 1]
    /\ \/ BeatBody
       \/ StallKill > 0 /\ FrameBody

\* ExpireLeases' stall branch declares r Dead with its lease live. r never stops simulating while it
\* runs, so every such death of a running r is a cut read as a game-thread stall (SE-2503).
StallSweep ==
    /\ StallDue
    /\ reg' = Dead(reg)
    /\ hist' = [hist EXCEPT !.stallDead = @ \/ up]
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, budget, diskVars, outbox, st, snap, uvars>>

\* The heartbeat of a Dead epoch is answered 409: the node drops what it holds and exits.
Fence409 ==
    /\ FenceDue
    /\ up' = FALSE
    /\ live' = [live EXCEPT ![R] = 0]
    /\ frozen' = [frozen EXCEPT ![R] = FALSE]
    /\ staged' = [staged EXCEPT ![R] = "none"]
    /\ cl' = DropAt(R)
    \* FenceForRejection drops the WaOutbox (SE-2366); the voxel outbox only with VoxelFence.
    /\ outbox' = {k \in outbox : k = "voxel" /\ ~VoxelFence}
    /\ bodyR' = FALSE
    /\ UNCHANGED <<link, reg, ep, gw, body, held, unsaved, lost, gwHas, cutAge, rhold, gwLost,
                   budget, diskVars, hist, st, snap, rquiet, chr>>

\* A Dead epoch that still runs (behind the cut, or after the return until its 409) writes:
\* a World Authority command, a voxel edit, a plugin storage record. Each waits until the link
\* carries it: WaOutbox and the plugin's storage retry in memory, the voxel outbox in files.
ZombieWork(k) ==
    /\ Zombie /\ live[R] > 0 /\ k \notin outbox
    /\ outbox' = outbox \cup {k}
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, budget, diskVars, hist, st, snap, uvars>>

\* The write reaches the main host. The sender is any process of r: the voxel outbox is on disk
\* and a restart from the same data root sends "entries left from a previous session". The World
\* Authority checks its own generation and the storage service its join token.
ZombieWrite(k) ==
    /\ k \in outbox /\ link /\ up
    /\ outbox' = outbox \ {k}
    /\ hist' = IF Refused(k) THEN hist
               ELSE [hist EXCEPT !.zombieWrote =
                        @ \cup {IF k = "storage" /\ StorageFence /\ StorageGraceOpen THEN "storage-grace" ELSE k}]
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, budget, diskVars, st, snap, uvars>>

StoragePing ==
    /\ StoragePingDue
    /\ st' = [st EXCEPT !.age = StorageVerdict]
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, budget, diskVars, outbox, hist, snap, uvars>>

\* The Registry does not answer the storage service in time while the Gateway runs on (ask()
\* returns no verdict). Counted with the Gateway restarts, which do the same.
StorageNoVerdict ==
    /\ StorageGrace > 0 /\ ~st.down
    /\ budget.restarts < MaxGwRestarts
    /\ budget' = [budget EXCEPT !.restarts = @ + 1]
    /\ st' = [st EXCEPT !.down = TRUE]
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, diskVars, outbox, hist, snap, uvars>>

\* The Registry answers the storage service again.
StorageBack ==
    /\ st.down
    /\ st' = [st EXCEPT !.down = FALSE]
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, budget, diskVars, outbox, hist, snap, uvars>>

Crash ==
    /\ up
    /\ budget.crashes < MaxCrashes
    /\ budget' = [budget EXCEPT !.crashes = @ + 1]
    /\ up' = FALSE
    /\ live' = [live EXCEPT ![R] = 0]
    /\ frozen' = [frozen EXCEPT ![R] = FALSE]
    /\ staged' = [staged EXCEPT ![R] = "none"]
    /\ cl' = DropAt(R)
    /\ outbox' = outbox \cap {"voxel"}            \* what is in memory dies with the process
    /\ st' = [st EXCEPT !.age = -1]                 \* and so does its storage connection
    /\ bodyR' = FALSE
    /\ UNCHANGED <<link, reg, ep, gw, body, held, unsaved, lost, gwHas, cutAge, rhold, gwLost,
                   diskVars, hist, snap, rquiet, chr>>

\* cluster-hostd starts r again as a spare. Registering needs the Registry; the old epoch is
\* expired on the way.
\* Units: the old epoch's unit row is not moved here: the next sweep finds its owner lost (another
\* epoch) and reassigns it (Reassign), to the restarted r first, which is in the lost owner's region.
Restart ==
    /\ ~up /\ link
    /\ reg' = [(IF Units THEN [reg EXCEPT !.rState = "Dead"] ELSE Dead(reg)) EXCEPT !.rEp = reg.rEp + 1, !.rState = "Active", !.lease = 0, !.stall = 0,
                                !.heard = 0, !.fgv = StallKill,
                                !.win = Heard(@)]
    /\ ep' = reg.rEp + 1
    /\ up' = TRUE
    /\ WindowWritten
    /\ rquiet' = 0
    /\ UNCHANGED <<link, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas, cutAge,
                   rhold, gwLost, budget, outbox, hist, st, snap, chr, bodyR>>

\* The Gateway restarts. Nothing expires for one lease TTL after a start (_expiryHoldUntil), so
\* the leases start fresh. Before SE-2367 the window was a dictionary in memory and was lost;
\* now it is in the persisted state. A clean stop or a swap writes the state first (Checkpoint);
\* a crash reloads the state file, which can be up to PersistEvery old. The new process knows
\* no session and no lost relay: each relay's snapshot ends the sessions it reports. The
\* held-source cap counts again from the first pass (_heldSources is in memory).
\* SE-2298 (PR 339, StallShield): the Registry's lock was held for half a TTL or more, so the lease
\* sweep runs late. A lease still live at the previous sweep gets a full TTL from now, as after a
\* restart; a lapsed one (the window's included) expires as usual. Counted with the restarts.
GwStall ==
    /\ budget.restarts < MaxGwRestarts
    /\ reg.rState = "Active" /\ ~Lapsed
    /\ budget' = [budget EXCEPT !.restarts = @ + 1]
    /\ reg' = [reg EXCEPT !.lease = 0]
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, diskVars, outbox, snap, st, hist, uvars>>

GwRestart(clean) ==
    /\ budget.restarts < MaxGwRestarts
    /\ budget' = [budget EXCEPT !.restarts = @ + 1]
    \* NormalizeState starts the stall clocks again from the boot; no node has been heard yet.
    /\ reg' = [reg EXCEPT !.lease = 0, !.stall = 0, !.heard = TTL, !.fgv = StallKill,
                          !.win = IF clean THEN reg.win ELSE winDisk]
    /\ winDisk' = reg'.win
    /\ flushAge' = 0
    /\ gw' = "Idle"
    /\ held' = [held EXCEPT !.age = 0]
    /\ cl' = [c \in Clients |-> IF cl[c].st = "gone" THEN cl[c] ELSE Gone(c)]
    /\ gwHas' = [c \in Clients |-> FALSE]
    \* SE-2510: the new process has not seen the relay yet; across a cut it counts it as lost
    /\ gwLost' = IF RelayReturn /\ ~link THEN [NoLost EXCEPT !.on = TRUE] ELSE NoLost
    \* The storage service asks the Registry over HTTP: it gets no verdict until StorageBack.
    /\ st' = IF StorageGrace > 0 THEN [st EXCEPT !.down = TRUE] ELSE st
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, body, unsaved, lost, cutAge, rhold, outbox,
                   hist, snap, uvars>>

\* A save of the owner's copy reaches the main host.
Save ==
    /\ SaveDue
    /\ unsaved' = 0
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, lost, cl, gwHas,
                   cutAge, rhold, gwLost, budget, hist, diskVars, outbox, st, snap, uvars>>

\* The takeover: m claims the released partition and loads it from the save copies on its host.
\* Units: the sweep made m the owner already; m resumes the unit from the Registry's save.
Recover ==
    /\ IF Units THEN reg.owner.node = M ELSE reg.owner.node = None
    /\ ~SweepDue
    /\ gw = "Idle" /\ reg.rec.state \notin {"Begun", "Committed"}
    /\ live[M] = 0 /\ ~frozen[M]
    /\ reg' = [reg EXCEPT !.owner = Row(M, 1, @.gen)]
    /\ live' = [live EXCEPT ![M] = reg.owner.gen]
    /\ lost' = Max(lost, unsaved)
    /\ unsaved' = 0
    /\ UNCHANGED <<link, up, ep, frozen, staged, gw, body, held, cl, gwHas, cutAge, rhold,
                   gwLost, budget, hist, diskVars, outbox, st, snap, uvars>>

\* A restarted r claims the released partition again from the saves on its own host
\* (ClaimPartition at startup: any active node may claim a row whose owner is not live). The
\* main host's copy is as old as before.
\* Units: a restarted r gets no unit by a claim. The sweep gave it the unit (Reassign), and it
\* resumes from the Registry's save or its host's copy of the same stamp: what was not saved is lost.
RecoverR ==
    /\ IF Units THEN reg.owner.node = R /\ reg.owner.ep = ep ELSE reg.owner.node = None
    /\ ~SweepDue /\ ~BeatDue
    /\ gw = "Idle" /\ reg.rec.state \notin {"Begun", "Committed"}
    /\ link /\ up /\ reg.rEp = ep /\ reg.rState = "Active"
    /\ live[R] = 0 /\ ~frozen[R] /\ staged[R] # "imported"
    /\ reg' = [reg EXCEPT !.owner = Row(R, ep, @.gen)]
    /\ live' = [live EXCEPT ![R] = reg.owner.gen]
    /\ lost' = IF Units THEN Max(lost, unsaved) ELSE lost
    /\ unsaved' = IF Units THEN 0 ELSE unsaved
    /\ UNCHANGED <<link, up, ep, frozen, staged, gw, body, held, cl, gwHas, cutAge,
                   rhold, gwLost, budget, hist, diskVars, outbox, st, snap, uvars>>

\* The fenced-orphan purge on m.
PurgeM ==
    /\ live[M] > 0 /\ ~frozen[M] /\ ~OwnedAt(M, 1, live[M])
    /\ live' = [live EXCEPT ![M] = 0]
    /\ cl' = DropAt(M)
    /\ UNCHANGED <<link, reg, up, ep, frozen, staged, gw, body, held, unsaved, lost, gwHas,
                   cutAge, rhold, gwLost, budget, hist, diskVars, outbox, st, snap, uvars>>

\* Units: ReconcileUnits in the sweep after r restarted: the restarted r is in the lost owner's
\* region and comes first; a Dead r leaves m.
Reassign ==
    /\ ReassignDue
    /\ reg' = [reg EXCEPT !.owner = IF reg.rState = "Active" THEN Row(R, reg.rEp, @.gen + 1)
                                                            ELSE Row(M, 1, @.gen + 1)]
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, budget, hist, diskVars, outbox, st, snap, uvars>>

\* Units: ResolveCharacterRoute and LoadSavedBody. While the character row's node is not lost (its
\* epoch Active, held by the window or not), a join waits for it. Once it is lost, the join waits
\* character.lostNodeSeconds and loads the body from its CharacterSave on a serving node: m, or a
\* restarted r.
LoadSavedBody(t) ==
    /\ Units /\ chr.at = R /\ (reg.rEp # chr.ep \/ reg.rState = "Dead")
    /\ t = M \/ (link /\ up /\ reg.rEp = ep /\ reg.rState = "Active")
    /\ chr' = [at |-> t, ep |-> IF t = M THEN 1 ELSE ep]
    /\ bodyR' = (t = R \/ bodyR)
    /\ UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved, lost, cl,
                   gwHas, cutAge, rhold, gwLost, budget, hist, diskVars, outbox, st, snap, rquiet>>

-----------------------------------------------------------------------------
(* The handover, reduced from Models/Handover: capture, import with the body, registry.Commit, *)
(* the target's commit, the source's release, and the failure path with SE-2235's fence.       *)

HoUnchanged == UNCHANGED <<link, up, ep, unsaved, lost, gwHas, cutAge, rhold, gwLost, diskVars,
                            outbox, st, snap, uvars>>

GwBegin(s, d) ==
    /\ gw = "Idle" /\ s # d
    /\ budget.transfers < MaxTransfers
    /\ reg.rec.state \in {"None", "Aborted", "Done"}
    /\ ~Paused /\ ~SweepDue /\ ~Lapsed
    /\ ~BeatDue                                 \* the balancer plans from r's last report
    /\ \A c \in Clients : cl[c].st # "held"      \* no handover of a held session starts
    /\ reg.owner.node = s /\ NodeActive(s, reg.owner.ep) /\ NodeActive(d, EpochOf(d))
    /\ budget' = [budget EXCEPT !.transfers = @ + 1]
    /\ reg' = [reg EXCEPT !.rec = [NoRec EXCEPT !.state = "Begun", !.src = s, !.dst = d,
                                                !.srcEp = reg.owner.ep, !.dstEp = EpochOf(d),
                                                !.gen = reg.owner.gen]]
    /\ gw' = "Capture"
    /\ body' = FALSE
    /\ hist' = [hist EXCEPT !.thawed = FALSE]
    /\ UNCHANGED <<live, frozen, staged, held, cl, st, snap, uvars>>
    /\ HoUnchanged

GwCaptured ==
    LET r == reg.rec
    IN  /\ gw = "Capture"
        /\ Reach(r.src, r.srcEp) /\ live[r.src] = r.gen /\ ~frozen[r.src]
        /\ frozen' = [frozen EXCEPT ![r.src] = TRUE]
        /\ body' = TRUE
        /\ gw' = "Import"
        /\ UNCHANGED <<reg, live, staged, held, cl, budget, hist, st, snap, uvars>>
        /\ HoUnchanged

\* The body reaches the target, at any later time. The target has its grant validated by the
\* Registry, which claims the transfer; a fenced or settled transfer is refused (SE-2235).
OnImport ==
    LET r == reg.rec
        d == r.dst
        valid == /\ NodeActive(d, r.dstEp) /\ staged[d] = "none"
                 /\ ~r.fenced /\ r.state = "Begun"
    IN  /\ body /\ d # None /\ Reach(d, r.dstEp)
        /\ body' = FALSE
        /\ IF valid
              THEN /\ staged' = [staged EXCEPT ![d] = "imported"]
                   /\ reg' = [reg EXCEPT !.rec.claimed = TRUE]
              ELSE UNCHANGED <<staged, reg, st, snap, uvars>>
        /\ UNCHANGED <<live, frozen, gw, held, cl, budget, hist, st, snap, uvars>>
        /\ HoUnchanged

\* registry.Activate and registry.Commit: the commit point.
GwCommit ==
    LET r == reg.rec
    IN  /\ gw = "Import" /\ ~SweepDue
        /\ staged[r.dst] = "imported" /\ Reach(r.dst, r.dstEp)
        /\ r.state = "Begun" /\ NodeActive(r.dst, r.dstEp) /\ OwnedAt(r.src, r.srcEp, r.gen)
        /\ reg' = [reg EXCEPT !.rec.state = "Committed",
                              !.owner = Row(r.dst, r.dstEp, r.gen + 1)]
        /\ gw' = "TargetCommit"
        /\ UNCHANGED <<live, frozen, staged, body, held, cl, budget, hist, st, snap, uvars>>
        /\ HoUnchanged

GwTargetCommitted ==
    LET r == reg.rec
    IN  /\ gw = "TargetCommit"
        /\ Reach(r.dst, r.dstEp) /\ staged[r.dst] = "imported"
        /\ live' = [live EXCEPT ![r.dst] = r.gen + 1]
        /\ staged' = [staged EXCEPT ![r.dst] = "none"]
        /\ cl' = Switch(r.src, r.dst)
        /\ gw' = "Release"
        /\ UNCHANGED <<reg, frozen, body, held, budget, hist, st, snap, uvars>>
        /\ HoUnchanged

GwReleased ==
    LET r == reg.rec
    IN  /\ gw = "Release"
        /\ Reach(r.src, r.srcEp)
        /\ frozen' = [frozen EXCEPT ![r.src] = FALSE]
        /\ live' = [live EXCEPT ![r.src] = 0]
        /\ reg' = [reg EXCEPT !.rec.state = "Done"]
        /\ gw' = "Idle"
        /\ UNCHANGED <<staged, body, held, cl, budget, hist, st, snap, uvars>>
        /\ HoUnchanged

\* After the commit a failure cleans up nothing: reconciliation finishes the handover.
GwGiveUp ==
    /\ gw \in {"TargetCommit", "Release"}
    /\ gw' = "Idle"
    /\ UNCHANGED <<reg, live, frozen, staged, body, held, cl, budget, hist, st, snap, uvars>>
    /\ HoUnchanged

Thawed(s) == [frozen EXCEPT ![s] = FALSE]

\* A timeout or an error before the commit. The discard goes to the target, then the thaw to
\* the source. main thaws whether or not the discard arrived. With the fix an unanswered discard
\* fences a target that has not claimed its import, and leaves the source frozen (source-held)
\* for one that has.
GwFail ==
    LET r == reg.rec
        s == r.src
        d == r.dst
        sr == Reach(s, r.srcEp)
        dr == Reach(d, r.dstEp)
        hold == ~dr /\ r.claimed
        \* SourceCleanup: "release" once the row is no longer the source's at this generation.
        stale == ~OwnedAt(s, r.srcEp, r.gen)
    IN  /\ gw \in {"Capture", "Import"}
        /\ gw' = "Idle"
        /\ IF gw = "Capture"
              THEN /\ reg' = [reg EXCEPT !.rec.state = "Aborted"]
                   /\ UNCHANGED <<frozen, staged, held, hist, live, cl, st, snap, uvars>>
              ELSE /\ staged' = IF dr THEN [staged EXCEPT ![d] = "discarded"] ELSE staged
                   /\ frozen' = IF sr /\ ~hold THEN Thawed(s) ELSE frozen
                   /\ live' = IF sr /\ ~hold /\ stale THEN [live EXCEPT ![s] = 0] ELSE live
                   /\ cl' = IF sr /\ ~hold /\ stale THEN DropAt(s) ELSE cl
                   /\ hist' = IF sr /\ ~hold /\ ~stale THEN [hist EXCEPT !.thawed = TRUE] ELSE hist
                   /\ held' = IF hold THEN [on |-> TRUE, age |-> 0] ELSE held
                   /\ reg' = [reg EXCEPT
                        !.rec.state = IF dr /\ sr THEN "Aborted" ELSE @,
                        !.rec.fenced = IF ~dr /\ ~r.claimed THEN TRUE ELSE @]
        /\ UNCHANGED <<body, budget, st, snap, uvars>>
        /\ HoUnchanged

\* One reconciliation pass over an open record (DecideReconciliation). It waits while a side
\* that cannot be reached still has a live or held lease.
Reconcile ==
    LET r == reg.rec
        s == r.src
        d == r.dst
        sr == Reach(s, r.srcEp)
        dr == Reach(d, r.dstEp)
        srcLive == NodeLive(s, r.srcEp)
        tgtLive == NodeLive(d, r.dstEp)
        genCurrent == OwnedAt(s, r.srcEp, r.gen)
        tgtReady == /\ dr /\ NodeActive(d, r.dstEp)
                    /\ (staged[d] = "imported" \/ live[d] = r.gen + 1)
        tgtNone == dr /\ staged[d] = "none" /\ live[d] # r.gen + 1
        srcViable == (genCurrent /\ srcLive) \/ (sr /\ live[s] = r.gen)
        tgtOwnerLive == OwnedAt(d, r.dstEp, r.gen + 1) /\ tgtLive
        act == IF r.state = "Committed"
                  THEN IF tgtReady \/ (tgtOwnerLive /\ tgtNone) THEN "complete" ELSE "recover"
                  ELSE IF ~genCurrent THEN "recover"
                  ELSE IF srcViable THEN "abort"
                  ELSE IF tgtReady THEN "complete"
                  ELSE "recover"
        discard == dr /\ staged[d] \in {"imported", "none"}
        expected == IF r.state = "Committed" THEN Row(d, r.dstEp, r.gen + 1)
                    ELSE Row(s, r.srcEp, r.gen)
        \* SE-2362: the frozen copy thaws only while the row is still its own and nothing was
        \* committed; otherwise it is released (closed).
        rel == /\ sr /\ frozen[s]
               /\ (r.state = "Committed" \/ ~genCurrent)
    IN  /\ ReconcileDue
        /\ held' = [on |-> FALSE, age |-> 0]
        /\ CASE act = "abort" ->
                    /\ staged' = IF discard THEN [staged EXCEPT ![d] = "discarded"] ELSE staged
                    /\ frozen' = IF sr THEN Thawed(s) ELSE frozen
                    /\ hist' = IF sr /\ frozen[s] THEN [hist EXCEPT !.thawed = TRUE] ELSE hist
                    /\ reg' = [reg EXCEPT !.rec.state = "Aborted"]
                    /\ UNCHANGED <<live, cl, st, snap, uvars>>
             [] act = "complete" ->
                    /\ staged' = IF dr THEN [staged EXCEPT ![d] = "none"] ELSE staged
                    /\ live' = [n \in Nodes |->
                                    IF n = d /\ dr THEN r.gen + 1
                                    ELSE IF n = s /\ sr THEN 0 ELSE live[n]]
                    /\ frozen' = IF sr THEN Thawed(s) ELSE frozen
                    /\ cl' = Switch(s, d)
                    /\ reg' = [reg EXCEPT !.rec.state = "Done",
                                          !.owner = Row(d, r.dstEp, r.gen + 1)]
                    /\ UNCHANGED <<hist, st, snap, uvars>>
             [] act = "recover" ->
                    /\ staged' = IF discard THEN [staged EXCEPT ![d] = "discarded"] ELSE staged
                    /\ frozen' = IF sr THEN Thawed(s) ELSE frozen
                    /\ live' = IF rel THEN [live EXCEPT ![s] = 0] ELSE live
                    /\ cl' = IF rel THEN DropAt(s) ELSE cl
                    /\ hist' = IF sr /\ frozen[s] /\ ~rel THEN [hist EXCEPT !.thawed = TRUE]
                               ELSE hist
                    /\ reg' = [reg EXCEPT
                            !.rec.state = IF @ = "Committed" THEN "Done" ELSE "Aborted",
                            !.owner = IF @ = expected THEN Row(None, 0, @.gen + 1) ELSE @]
        /\ UNCHANGED <<gw, body, budget, st, snap, uvars>>
        /\ HoUnchanged

\* CapHeldSource: a target that claimed its import, keeps its lease and cannot be reached is
\* declared Dead when the source was held for the cap. DeclareDead passes the window's hold.
CapHeld ==
    /\ CapDue /\ ~SweepDue
    /\ reg' = Dead(reg)
    /\ held' = [on |-> FALSE, age |-> 0]
    /\ hist' = [hist EXCEPT !.deadInWindow = @ \/ Held, !.windowLost = TRUE]
    /\ UNCHANGED <<link, up, ep, live, frozen, staged, gw, body, unsaved, lost, cl, gwHas,
                   cutAge, rhold, gwLost, budget, diskVars, outbox, st, snap, uvars>>

-----------------------------------------------------------------------------
(* Relays and sessions *)

SessUnchanged == UNCHANGED <<link, reg, up, ep, live, frozen, staged, gw, body, held, unsaved,
                             lost, cutAge, budget, diskVars, outbox, st, uvars>>

\* SE-2417: a loss within Quiet of the window's return continues the Registry's window, so the
\* relay's hold and the Gateway's hold of its sessions end by that window's end, whatever their own
\* hold says. The code ends them ContinuedHoldLead (5 s) before it; here TTL - Detect ticks.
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
    /\ UNCHANGED <<gwHas, hist, st, snap, uvars>>
    /\ SessUnchanged

\* The relay's hold ends without the Gateway: every client is force-reconnected.
RelayHoldEnd ==
    /\ RelayEndDue
    /\ rhold' = [rhold EXCEPT !.st = "over"]
    /\ cl' = [c \in Clients |->
                IF cl[c].via = "region" /\ cl[c].st # "gone" THEN Gone(c) ELSE cl[c]]
    /\ UNCHANGED <<gwHas, gwLost, hist, st, snap, uvars>>
    /\ SessUnchanged

DropRegionSessions == gwHas' = [c \in Clients |-> gwHas[c] /\ cl[c].via # "region"]

\* EndRegionHold: the Gateway's hold of the relay's sessions ends.
GwHoldEnd ==
    /\ GwEndDue
    /\ DropRegionSessions
    /\ UNCHANGED <<cl, rhold, gwLost, hist, st, snap, uvars>>
    /\ SessUnchanged

\* The IPC is back: SessionsSnapshot and OnSessionsSnapshot. A hold that had not run out is
\* remembered for Quiet (back = 0); one that had run out is forgotten (hold_until is None at
\* Ready, LostAtTicks was zeroed by the sweep). A session the Gateway no longer
\* knows is ended on the relay; a session the relay lost is removed on the Gateway. A kept client
\* of a main-host node is attached again (SE-2330: OnRegionLinkState clears its old attachment).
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
                         /\ \E c \in Clients : cl[c].via = "region" /\ cl[c].st # "gone" /\ ~gwHas[c]),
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
    /\ UNCHANGED <<gwHas, rhold, gwLost, hist, st, snap, uvars>>
    /\ SessUnchanged

\* A disconnected client joins again, through the main relay or a connected region relay, and
\* is routed to the partition's owner.
Rejoin(c, via) ==
    LET n == reg.owner.node
    IN  /\ cl[c].st = "gone"
        /\ n # None /\ Sim(n) /\ ~SweepDue
        /\ via = "region" => (rhold.st = "none" /\ ~gwLost.on /\ link)
        /\ link \/ (via = "main" /\ n = M)
        /\ cl' = [cl EXCEPT ![c] = [st |-> "play", at |-> n, via |-> via]]
        /\ gwHas' = [gwHas EXCEPT ![c] = TRUE]
        /\ snap' = IF snap.pending /\ via = "region" THEN [snap EXCEPT !.fresh = @ \cup {c}] ELSE snap
        /\ UNCHANGED <<rhold, gwLost, hist, st>>
        /\ SessUnchanged

-----------------------------------------------------------------------------

Init ==
    \E o \in Nodes :
        /\ link = TRUE
        /\ reg = [owner |-> Row(o, 1, 1), rEp |-> 1, rState |-> "Active", lease |-> 0,
                  stall |-> 0, heard |-> 0, sib |-> 0, late |-> 0, fgv |-> StallKill, upFor |-> FrameLag, win |-> NoWin, rec |-> NoRec]
        /\ up = TRUE
        /\ ep = 1
        /\ live = [n \in Nodes |-> IF n = o THEN 1 ELSE 0]
        /\ frozen = [n \in Nodes |-> FALSE]
        /\ staged = [n \in Nodes |-> "none"]
        /\ gw = "Idle"
        /\ body = FALSE
        /\ held = [on |-> FALSE, age |-> 0]
        /\ unsaved = 0
        /\ lost = 0
        /\ cl = [c \in Clients |-> [st |-> "play", at |-> o,
                                    via |-> IF c = "cm" THEN "main" ELSE "region"]]
        /\ gwHas = [c \in Clients |-> TRUE]
        /\ cutAge = 0
        /\ rhold = NoHold
        /\ gwLost = NoLost
        /\ budget = [cuts |-> 0, transfers |-> 0, crashes |-> 0, restarts |-> 0, leaks |-> 0]
        /\ winDisk = NoWin
        /\ flushAge = 0
        /\ outbox = {}
        /\ snap = [pending |-> FALSE, fresh |-> {}, inHold |-> FALSE]
        /\ st = [down |-> FALSE, age |-> IF StorageGrace > 0 THEN 0 ELSE -1]
        /\ hist = [thawed |-> FALSE, dropped |-> FALSE, zombieWrote |-> {},
                   deadInWindow |-> FALSE, windowLost |-> FALSE,
                   joinDropped |-> FALSE, stallDead |-> FALSE, earlyDead |-> FALSE]
        /\ rquiet = 0
        /\ chr = IF Units THEN [at |-> R, ep |-> 1] ELSE [at |-> None, ep |-> 0]
        /\ bodyR = Units

Handover == \/ \E s, d \in Nodes : GwBegin(s, d)
            \/ GwCaptured \/ OnImport \/ GwCommit \/ GwTargetCommitted \/ GwReleased
            \/ GwGiveUp \/ GwFail \/ Reconcile
Sessions == LinkTimeout \/ RelayHoldEnd \/ GwHoldEnd \/ Reconnect \/ Snapshot \/ MainBack
RejoinAny == \E c \in Clients, via \in {"main", "region"} : Rejoin(c, via)

Zombies == \E k \in Writes : ZombieWork(k) \/ ZombieWrite(k)
Next == \/ StallSweep \/ FrameBeat
        \/ Tick \/ Flush \/ StoragePing \/ StorageNoVerdict \/ StorageBack \/ Cut \/ Straggler \/ Leak \/ Heal \/ Sweep \/ Beat \/ Fence409 \/ Zombies \/ Crash \/ Restart
        \/ (\E clean \in BOOLEAN : GwRestart(clean)) \/ GwStall \/ Save \/ Recover \/ RecoverR \/ PurgeM \/ Handover \/ CapHeld \/ Sessions \/ RejoinAny
        \/ Reassign \/ \E t \in Nodes : LoadSavedBody(t)

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself. The link comes back by itself too (Heal); cuts, crashes
\* and Gateway restarts are bounded and carry no fairness.
Fairness ==
    /\ WF_vars(Tick) /\ WF_vars(Flush) /\ WF_vars(StoragePing) /\ WF_vars(StorageBack) /\ WF_vars(Heal) /\ WF_vars(Sweep) /\ WF_vars(Beat) /\ WF_vars(Fence409)
    /\ WF_vars(StallSweep) /\ WF_vars(FrameBeat)
    /\ WF_vars(Restart) /\ WF_vars(Save) /\ WF_vars(Recover \/ RecoverR) /\ WF_vars(PurgeM)
    /\ WF_vars(GwCaptured) /\ WF_vars(OnImport) /\ WF_vars(GwCommit)
    /\ WF_vars(GwTargetCommitted) /\ WF_vars(GwReleased) /\ WF_vars(GwFail \/ GwGiveUp)
    /\ SF_vars(Reconcile) /\ WF_vars(CapHeld)
    /\ WF_vars(LinkTimeout) /\ WF_vars(RelayHoldEnd) /\ WF_vars(GwHoldEnd)
    /\ WF_vars(Reconnect) /\ WF_vars(Snapshot) /\ WF_vars(MainBack) /\ SF_vars(RejoinAny)
    /\ WF_vars(Reassign)
    \* Units: r's resume of a unit the sweep gave it is a step of its own here, between two heartbeats
    \* (~BeatDue); in the code it runs beside them. Strong fairness lets the heartbeats go on meanwhile.
    /\ SF_vars(Units /\ RecoverR)

FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ link \in BOOLEAN /\ up \in BOOLEAN /\ ep \in Nat /\ body \in BOOLEAN
    /\ reg.owner.node \in Nodes \cup {None} /\ reg.owner.gen \in Nat
    /\ reg.rState \in {"Active", "Dead"} /\ reg.lease \in 0..LeaseCap
    /\ reg.sib \in 0..TTL /\ reg.late \in 0..Skew
    /\ reg.fgv \in 0..StallKill /\ reg.upFor \in 0..FrameLag
    /\ reg.stall \in 0..StallKill /\ reg.heard \in 0..TTL
    /\ reg.win.st \in {"none", "open", "resumed"} /\ reg.win.age \in 0..Hold
    /\ reg.win.since \in 0..Quiet
    /\ reg.rec.state \in {"None", "Begun", "Committed", "Aborted", "Done"}
    /\ live \in [Nodes -> Nat] /\ frozen \in [Nodes -> BOOLEAN]
    /\ staged \in [Nodes -> {"none", "imported", "discarded"}]
    /\ gw \in {"Idle", "Capture", "Import", "TargetCommit", "Release"}
    /\ held.on \in BOOLEAN /\ unsaved \in 0..UnsavedCap /\ lost \in 0..UnsavedCap
    /\ \A c \in Clients : /\ cl[c].st \in {"play", "held", "gone"} /\ cl[c].at \in Nodes
                          /\ cl[c].via \in {"main", "region"}
    /\ gwHas \in [Clients -> BOOLEAN]
    /\ rhold.st \in {"none", "hold", "over"} /\ gwLost.on \in BOOLEAN
    /\ winDisk.st \in {"none", "open", "resumed"} /\ flushAge \in 0..PersistEvery
    /\ outbox \subseteq Writes /\ hist.zombieWrote \subseteq Writes \cup {"storage-grace"}
    /\ snap.pending \in BOOLEAN /\ snap.inHold \in BOOLEAN /\ snap.fresh \subseteq Clients
    /\ st.down \in BOOLEAN /\ st.age \in -1..StorageGrace
    /\ rquiet \in 0..TTL /\ chr.at \in Nodes \cup {None} /\ bodyR \in BOOLEAN

\* S1: two copies of the partition simulate only while one of them is a Dead epoch that has not
\* had its heartbeat answered yet (SE-2340). Never two copies the Registry both takes as live.
OneLiveCopy == (Sim(M) /\ Sim(R)) => Zombie

\* S2: the Registry's owner is never a Dead epoch, and a takeover claims a released row only.
OwnerNotDead == reg.owner.node = R => (reg.owner.ep = reg.rEp /\ reg.rState = "Active")

\* S3: no client plays on a region node whose epoch the Registry has declared Dead, behind the
\* cut. (With the link up the 409 is due at once: Fence409 is urgent.)
NoClientOnZombie ==
    \A c \in Clients : ~(cl[c].st = "play" /\ cl[c].at = R /\ Zombie /\ live[R] > 0 /\ ~link)

\* S4: nothing a Dead epoch sends after the takeover is accepted: no World Authority command,
\* no voxel edit, no plugin storage record of a rolled-back timeline.
NoZombieWrite == hist.zombieWrote = {}
\* SE-2446's stated bound: the only write of a Dead epoch is a storage write the service admitted
\* on the connection's last "member" verdict, while the Registry gave none, within StorageGrace.
\* SE-2478: a client that joined through a region relay as it reconnected keeps its session.
JoinSurvivesSnapshot == ~hist.joinDropped
ZombieWriteInGrace == hist.zombieWrote \subseteq {"storage-grace"}

\* S5: a copy imported by the target never exists after its source thawed (SE-2235), except on
\* a Dead epoch, which can no longer commit it.
NoCopyAfterThaw == \A n \in Nodes : ~(/\ hist.thawed /\ staged[n] = "imported"
                                        /\ reg.rec.state \in {"Begun", "Aborted"}
                                        /\ ~(n = R /\ Zombie))

\* S6: a client held through a cut that ends inside every hold is not dropped at the return.
KeptInsideHold == ~hist.dropped

\* S7: inside the link-loss window no node of the region host is declared Dead.
NoDeadInsideWindow == ~hist.deadInWindow

\* S12 (SE-2503): a node that simulates is not declared Dead as stalled. Its silence behind a cut
\* is the link's, not its game thread's.
NoStallFromCut == ~hist.stallDead
\* S13 (SE-2508): a region node that is up is not declared Dead during a cut before its host's
\* window could decide: no other node of the host keeps being heard while the link is down.
NoDeadBeforeWindow == ~hist.earlyDead
\* S14 (SE-2509): the whole family in one. r is up all the time, so whatever its host's link does
\* (cuts, heartbeats of r or another node getting through in any order, the frame heartbeat late
\* after a return), r is never declared Dead because of it: not by the stall branch (S12), not for
\* another node heard (S13), not inside its window (S7). Only a window that runs out may end it.
NoDeathFromCut == ~hist.stallDead /\ ~hist.earlyDead /\ ~hist.deadInWindow

\* S8: a takeover loses at most the save age, the lease that has to lapse and one window, and
\* one more lease per Gateway restart (nothing expires for a TTL after a start). Another node heard
\* late (SE-2508) delays the window by up to Skew plus the one TTL a lapse waits for it. A heartbeat
\* of r that leaks through the cut closes the window as a return; the cut is seen again only a TTL
\* later, past Quiet when Quiet < TTL, so a new window starts (finding F9): up to one more TTL and
\* window per leak.
RollbackBound == lost <= SaveEvery + TTL + Hold + budget.restarts * TTL
                         + budget.leaks * (TTL + Hold)
                         + (IF SiblingWait /\ Skew > 0 THEN Skew + TTL ELSE 0)

\* S15 (SE-2510): the rollback does not grow with the number of leaked heartbeats. A leak does not
\* resume the window while the relay is lost, so the window keeps its first opening. Only the last
\* leak before the window runs out can keep r running, up to one more TTL.
LeakFreeRollback == lost <= SaveEvery + TTL + Hold + budget.restarts * TTL
                            + (IF MaxLeaks > 0 THEN TTL ELSE 0)
                            + (IF SiblingWait /\ Skew > 0 THEN Skew + TTL ELSE 0)

\* S9: the commit point is the Registry's alone: a target is live only at a committed generation.
CommitNeedsRegistry == live[R] > 0 /\ ~Zombie => reg.owner.gen >= live[R]

\* S10: a node that is not a Dead epoch simulates only the copy the Registry has as its own
\* (SE-2362: no thaw of a source the Registry moved past).
NoStaleCopy == \A n \in Nodes : (Sim(n) /\ ~(n = R /\ Zombie)) => OwnedAt(n, IF n = M THEN 1 ELSE ep, live[n])

\* Units (SE-2943).
\* U1: never two simulating copies of the unit, a Dead epoch's included: r's self-fence stops it a
\* lease after its last answered heartbeat, long before its window runs out.
UnitOneSimulating == ~(Sim(M) /\ Sim(R))
\* U2: a takeover loses at most what r simulated after its last save reached the Registry: the save
\* interval and one lease to its self-fence, one more lease per heartbeat that leaked and was answered.
UnitRollbackBound == lost <= SaveEvery + (1 + budget.leaks) * TTL
\* U3: while r was never declared Dead (its first epoch is still Active), the unit stays at its first
\* unit epoch and nothing is lost: a return inside the window keeps everything.
UnitReturnKeeps == (reg.rEp = 1 /\ reg.rState = "Active") => (lost = 0 /\ reg.owner.gen = 1)
\* U4: the body is live on one node at most: never on m (loaded from its save) while r's process still
\* holds it and runs unfenced.
BodyLiveR == bodyR /\ up /\ ~RFenced
OneLiveBody == ~(BodyLiveR /\ chr.at = M)
\* U5: a body is loaded from its save only once its node is lost, never inside the window.
BodyWaitsInWindow == chr.at = M => (reg.rState = "Dead" \/ reg.rEp > 1)

\* L1: every window closes, by a return or by running out.
WindowCloses == Held ~> ~Held
\* L2: balancing resumes.
BalancingResumes == Paused ~> ~Paused
\* L3: a held session is attached again or reconnected, and a reconnected client plays again.
SessionsSettle == \A c \in Clients : (cl[c].st # "play") ~> (cl[c].st = "play")
\* L4: a Dead epoch that still runs is fenced.
ZombieFenced == Zombie ~> ~Zombie
\* L5: the partition ends up live on exactly the node the Registry has as its owner.
Settles == <>[](/\ reg.owner.node # None /\ Sim(reg.owner.node)
                /\ \A n \in Nodes : Sim(n) => n = reg.owner.node
                /\ \A c \in Clients : cl[c].st = "play" /\ cl[c].at = reg.owner.node)
\* L6: no source stays frozen.
Unfreezes == \A n \in Nodes : frozen[n] ~> ~frozen[n]
=============================================================================
