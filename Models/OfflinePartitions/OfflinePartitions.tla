------------------------- MODULE OfflinePartitions -------------------------
(***************************************************************************)
(* The offline lifecycle of one partition: its owner freezes it and offers *)
(* it offline, the Registry keeps an offline row, demand aims a directed   *)
(* load at a node, that node claims, settles the offline interval against  *)
(* the accounting clock and loads. The accounting clock is the World       *)
(* Authority's frame counter, committed to the Registry and read by the    *)
(* nodes through delayed replies and heartbeats.                           *)
(*                                                                         *)
(* README.md in this folder maps every variable and action to the design   *)
(* documents and to the code, and lists what is left out.                  *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Nodes,              \* regular nodes (model values)
    MaxTicks,           \* World Authority updates in one behavior
    MaxFreezes,         \* offline transitions the nodes may begin
    MaxDemands,         \* load requests (approach, join, call-up) in one behavior
    MaxSaves,           \* ordinary saves of a live copy in one behavior
    MaxNodeCrashes,     \* node process crashes
    MaxGatewayCrashes,  \* Gateway (Registry) process crashes
    MaxWaRestarts,      \* World Authority restarts (a new authority generation each)
    MaxLost,            \* lost answers and timeouts (offline offer, clock query)
    MaxFailedLoads,     \* failed recovery loads before the partition is held back for good
    LateReplyIgnored,   \* TRUE: the SE-2211 fix (cluster PR 255). FALSE: main.
    FreshWindow         \* TRUE: the clock sample is fetched ahead of the freeze (SE-2202,
                        \*       cluster PR 255). FALSE: main, the game thread waits for it.

ASSUME /\ MaxTicks \in Nat /\ MaxFreezes \in Nat /\ MaxDemands \in Nat /\ MaxSaves \in Nat
       /\ MaxNodeCrashes \in Nat /\ MaxGatewayCrashes \in Nat /\ MaxWaRestarts \in Nat
       /\ MaxLost \in Nat /\ MaxFailedLoads \in Nat
       /\ LateReplyIgnored \in BOOLEAN /\ FreshWindow \in BOOLEAN

VARIABLES
    reg,        \* the Registry's durable state: ownership row, offline row, newest save, clock
    req,        \* the directed load request of the offline row (flushed late: lost in a crash)
    regUp,      \* node -> the Registry takes the node's current incarnation as active
    inc,        \* node -> incarnation (the node epoch)
    alive,      \* node -> process is up
    copy,       \* node -> its in-memory copy of the partition
    off,        \* node -> its offline transition (m_offlining)
    offer,      \* node -> its offline offer on the wire, and the answer on its way back
    wake,       \* node -> its recovery claim and wake
    ask,        \* node -> its fresh clock query and the reply on its way back
    hb,         \* node -> the heartbeat answer on its way back (clock sample, authority generation)
    committed,  \* node -> the newest durable clock sample it accepted
    authGen,    \* node -> the authority generation it knows
    wa,         \* the World Authority: frame counter, generation, which tick each frame was
    now,        \* ticks so far; a tick is one completed World Authority update
    nextSave,   \* next save id
    used,       \* budgets used
    doubleEver,     \* history: a tick was credited twice to one copy
    lateRefusedEver,\* history: a clock reply older than the committed sample refused a freeze
    owed        \* history: ticks that passed while the partition was offline

vars == <<reg, req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
          wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

NoNode == "no node"
NoProfile == MaxTicks + 1       \* a save without an unpaid profile
Ticks == 1..MaxTicks
Frames == 0..MaxTicks

NoSave == [id |-> 0, gen |-> 0, content |-> {}, profile |-> NoProfile]
NoRow == [save |-> 0, by |-> NoNode]
NoReq == [node |-> NoNode, callUp |-> FALSE, fresh |-> FALSE]
NoCopy == [gen |-> 0, content |-> {}, st |-> "none"]
OffIdle == [phase |-> "Idle", final |-> NoSave]
NoOffer == [st |-> "none", inc |-> 0, gen |-> 0, save |-> 0, ok |-> FALSE, lost |-> FALSE]
NoWake == [phase |-> "None", gen |-> 0, save |-> NoSave, w |-> 0]
NoAsk == [st |-> "none", frame |-> 0, gen |-> 0]
NoSample == [frame |-> 0, gen |-> 0]        \* generation 0: no sample
NoBeat == [frame |-> 0, gen |-> 0, auth |-> 0]

Spend(what) == used' = [used EXCEPT ![what] = @ + 1]

-----------------------------------------------------------------------------
(* The accounting clock on a node: AccountingClock.Receive and Ready *)

\* Receive refuses the sample with an exception.
Throws(n, v) ==
    \/ v.gen > authGen[n]
    \/ /\ committed[n].gen > 0
       /\ v.frame < committed[n].frame
       /\ LateReplyIgnored => v.gen > committed[n].gen

\* The refusal SE-2211 is about: a sample of the same generation below the committed one.
LateReply(n, v) ==
    /\ v.gen <= authGen[n]
    /\ committed[n].gen > 0
    /\ v.gen = committed[n].gen
    /\ v.frame < committed[n].frame

\* Receive keeps the committed sample.
Keeps(n, v) ==
    /\ committed[n].gen > 0
    /\ \/ v.gen < committed[n].gen
       \/ LateReplyIgnored /\ v.frame < committed[n].frame

Received(n, v) == IF Throws(n, v) \/ Keeps(n, v) THEN committed[n] ELSE v

Ready(n) == committed[n].gen > 0 /\ committed[n].gen = authGen[n]

\* The ticks of the frames from (inclusive) to through (exclusive): what a settlement credits.
Settled(from, through) == {wa.tickOf[i] : i \in (from + 1)..through}

-----------------------------------------------------------------------------
(* Registry reads *)

Owns(n, g) == reg.owner = n /\ reg.gen = g
Offline == reg.row # NoRow
Simulating(n) == alive[n] /\ copy[n].st = "live"
Holds(n) == alive[n] /\ copy[n].st # "none"

\* DropOfflineRow and the end of the claim's Recovering mark.
Loaded(r) == [r EXCEPT !.row = NoRow, !.recovering = FALSE]

-----------------------------------------------------------------------------
(* The World Authority and the clock *)

\* A completed World Authority update. Every running copy lives through it.
WaTick ==
    /\ now < MaxTicks
    /\ now' = now + 1
    /\ wa' = [wa EXCEPT !.frame = @ + 1, !.tickOf = Append(@, now + 1)]
    /\ copy' = [n \in Nodes |->
                    IF Simulating(n) THEN [copy[n] EXCEPT !.content = @ \cup {now + 1}]
                    ELSE copy[n]]
    /\ owed' = IF Offline /\ reg.owner = NoNode THEN owed \cup {now + 1} ELSE owed
    /\ UNCHANGED <<reg, req, regUp, inc, alive, off, offer, wake, ask, hb, committed, authGen,
                   nextSave, used, doubleEver, lateRefusedEver>>

\* The World Authority's heartbeat carries its proposal; the Registry commits it.
WaCommit ==
    /\ reg.clock # [frame |-> wa.frame, gen |-> wa.gen]
    /\ reg' = [reg EXCEPT !.clock = [frame |-> wa.frame, gen |-> wa.gen]]
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The query handler: sample, commit to the Registry, then answer.
WaAnswer(n) ==
    /\ ask[n].st = "sent"
    /\ reg' = [reg EXCEPT !.clock = [frame |-> wa.frame, gen |-> wa.gen]]
    /\ ask' = [ask EXCEPT ![n] = [st |-> "replied", frame |-> wa.frame, gen |-> wa.gen]]
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, wake, hb, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* A new World Authority process: it seeds from the durable clock and loses the frames after it.
WaRestart ==
    /\ used.waRestarts < MaxWaRestarts
    /\ Spend("waRestarts")
    /\ LET kept == SubSeq(wa.tickOf, 1, reg.clock.frame)
       IN  /\ wa' = [frame |-> reg.clock.frame, gen |-> wa.gen + 1, tickOf |-> kept]
           /\ owed' = {t \in owed : \E i \in 1..Len(kept) : kept[i] = t}
    /\ UNCHANGED <<reg, req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed,
                   authGen, now, nextSave, doubleEver, lateRefusedEver>>

\* The Registry answers a node's heartbeat with its durable clock and the authority generation.
\* Only an answer that tells the node something new is modeled; it can still arrive late.
HbSend(n) ==
    /\ alive[n] /\ regUp[n]
    /\ hb[n] = NoBeat
    /\ reg.clock.frame > committed[n].frame \/ reg.clock.gen > committed[n].gen
            \/ wa.gen > authGen[n]
    /\ hb' = [hb EXCEPT ![n] = [frame |-> reg.clock.frame, gen |-> reg.clock.gen,
                                auth |-> wa.gen]]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, copy, off, offer, wake, ask, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The answer arrives, however late. A refused sample is dropped with a log line.
HbArrive(n) ==
    /\ alive[n] /\ hb[n] # NoBeat
    /\ LET v == [frame |-> hb[n].frame, gen |-> hb[n].gen]
           auth == IF hb[n].auth > authGen[n] THEN hb[n].auth ELSE authGen[n]
       IN  /\ authGen' = [authGen EXCEPT ![n] = auth]
           /\ committed' = [committed EXCEPT ![n] =
                               IF v.gen = 0 \/ v.gen > auth THEN @ ELSE Received(n, v)]
    /\ hb' = [hb EXCEPT ![n] = NoBeat]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, copy, off, offer, wake, ask, wa, now, nextSave,
                   used, doubleEver, lateRefusedEver, owed>>

-----------------------------------------------------------------------------
(* Going offline: PartitionPersistence.Offline.cs *)

\* The sweep picked the partition. The capture needs a fresh clock sample first: on main the game
\* thread waits for it, so nothing on the node runs; with FreshWindow the copy keeps running.
BeginOffline(n) ==
    /\ Simulating(n) /\ off[n].phase = "Idle" /\ wake[n].phase = "None"
    /\ Ready(n)
    /\ used.freezes < MaxFreezes
    /\ Spend("freezes")
    /\ off' = [off EXCEPT ![n] = [phase |-> "Asking", final |-> NoSave]]
    /\ ask' = [ask EXCEPT ![n] = [st |-> "sent", frame |-> 0, gen |-> 0]]
    /\ copy' = IF FreshWindow THEN copy ELSE [copy EXCEPT ![n].st = "blocked"]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, offer, wake, hb, committed, authGen, wa, now,
                   nextSave, doubleEver, lateRefusedEver, owed>>

\* Freeze the members and queue the Final, whose profile is stamped with the committed frame.
Freeze(n, frame) ==
    /\ copy' = [copy EXCEPT ![n].st = "frozen"]
    /\ off' = [off EXCEPT ![n] = [phase |-> "Saving",
                                  final |-> [id |-> 0, gen |-> copy[n].gen,
                                             content |-> copy[n].content,
                                             profile |-> frame]]]

\* Not started (BeginOffline's catch): the partition stays online.
NotStarted(n) ==
    /\ copy' = [copy EXCEPT ![n].st = "live"]
    /\ off' = [off EXCEPT ![n] = OffIdle]

\* The reply of the fresh clock query arrives.
AskReturns(n) ==
    /\ alive[n] /\ ask[n].st = "replied"
    /\ LET v == [frame |-> ask[n].frame, gen |-> ask[n].gen]
           ok == ~Throws(n, v) /\ Received(n, v).gen = authGen[n]
       IN  /\ ask' = [ask EXCEPT ![n] = NoAsk]
           /\ committed' = [committed EXCEPT ![n] = IF Throws(n, v) THEN @ ELSE Received(n, v)]
           /\ IF off[n].phase = "Asking"
                 THEN /\ IF ~ok THEN NotStarted(n)
                         ELSE IF FreshWindow
                                 THEN /\ off' = [off EXCEPT ![n].phase = "Fresh"]
                                      /\ UNCHANGED copy
                                 ELSE Freeze(n, Received(n, v).frame)
                      /\ UNCHANGED wake
                 ELSE /\ wake[n].phase = "Asking"
                      \* A refused clock fails the recovery (FailRecovery): the claim is released.
                      /\ wake' = [wake EXCEPT ![n] =
                                     IF ok THEN [@ EXCEPT !.phase = "Ready",
                                                          !.w = Received(n, v).frame]
                                     ELSE NoWake]
                      /\ UNCHANGED <<copy, off>>
           /\ lateRefusedEver' = (lateRefusedEver \/ (Throws(n, v) /\ LateReply(n, v)))
    /\ UNCHANGED <<reg, req, regUp, inc, alive, offer, hb, authGen, wa, now, nextSave, used,
                   doubleEver, owed>>

\* FreshWindow only: the freeze, some frames after the sample arrived.
FreezeNow(n) ==
    /\ alive[n] /\ off[n].phase = "Fresh"
    /\ IF Ready(n) /\ copy[n].st = "live"
          THEN /\ Freeze(n, committed[n].frame)
          ELSE /\ off' = [off EXCEPT ![n] = OffIdle]
               /\ UNCHANGED copy
    /\ UNCHANGED <<reg, req, regUp, inc, alive, offer, wake, ask, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The query or its reply is lost: the caller's timeout.
AskTimeout(n) ==
    /\ alive[n] /\ ask[n].st # "none"
    /\ used.lost < MaxLost
    /\ Spend("lost")
    /\ ask' = [ask EXCEPT ![n] = NoAsk]
    /\ IF off[n].phase = "Asking"
          THEN NotStarted(n) /\ UNCHANGED wake
          ELSE /\ wake' = [wake EXCEPT ![n] = NoWake]
               /\ UNCHANGED <<copy, off>>
    /\ UNCHANGED <<reg, req, regUp, inc, alive, offer, hb, committed, authGen, wa, now, nextSave,
                   doubleEver, lateRefusedEver, owed>>

\* AbortOffline: thaw, the partition stays online.
Abort(n) ==
    /\ copy' = [copy EXCEPT ![n].st = "live"]
    /\ off' = [off EXCEPT ![n] = OffIdle]

\* The Final is catalogued (or refused, when the node is not the owner any more), then the offer
\* is posted. A save id names one content for good (SE-2345): nextSave is never given back.
SaveCatalogued(n) ==
    /\ alive[n] /\ off[n].phase = "Saving"
    /\ IF regUp[n] /\ Owns(n, off[n].final.gen)
          THEN /\ reg' = [reg EXCEPT !.newest = [off[n].final EXCEPT !.id = nextSave]]
               /\ nextSave' = nextSave + 1
               /\ off' = [off EXCEPT ![n] = [phase |-> "Posting",
                                             final |-> [@.final EXCEPT !.id = nextSave]]]
               /\ offer' = [offer EXCEPT ![n] = [st |-> "sent", inc |-> inc[n],
                                                 gen |-> off[n].final.gen, save |-> nextSave,
                                                 ok |-> FALSE, lost |-> FALSE]]
               /\ UNCHANGED copy
          ELSE /\ Abort(n)
               /\ UNCHANGED <<reg, nextSave, offer>>
    /\ UNCHANGED <<req, regUp, inc, alive, wake, ask, hb, committed, authGen, wa, now, used,
                   doubleEver, lateRefusedEver, owed>>

\* POST /registry/partitions/offline and TakeOffline. The Registry may refuse an offer for a
\* reason outside the model (a player near, remote use, a pinned migration, the lobby partition).
\* SE-2338: an offer from a node that is not the owner at the offer's generation is refused first,
\* with OfflineOwnerLostException (RequireOfferOwner): the answer says the owner is lost.
RegHandleOffer(n) ==
    /\ offer[n].st = "sent"
    /\ regUp[n] /\ offer[n].inc = inc[n]
    /\ LET same == Offline /\ reg.row.save = offer[n].save /\ reg.row.by = n
           fits == ~Offline /\ Owns(n, offer[n].gen) /\ reg.newest.id = offer[n].save
       IN  \/ /\ same
              /\ offer' = [offer EXCEPT ![n].st = "answered", ![n].ok = TRUE]
              /\ UNCHANGED reg
           \/ /\ fits
              /\ reg' = [reg EXCEPT !.owner = NoNode, !.gen = @ + 1, !.recovering = FALSE,
                                    !.row = [save |-> offer[n].save, by |-> n]]
              /\ offer' = [offer EXCEPT ![n].st = "answered", ![n].ok = TRUE]
           \/ /\ ~same
              /\ offer' = [offer EXCEPT ![n].st = "answered", ![n].ok = FALSE,
                                         ![n].lost = ~Owns(n, offer[n].gen)]
              /\ UNCHANGED reg
    \* A new row has no load request.
    /\ req' = IF reg'.row # reg.row THEN NoReq ELSE req
    /\ UNCHANGED <<regUp, inc, alive, copy, off, wake, ask, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The answer arrives: FinishOffline closes the entities, AbortOffline thaws them. A refusal that
\* says the owner is lost closes them too (CloseOffline, SE-2338).
OfferReturns(n) ==
    /\ alive[n] /\ off[n].phase = "Posting" /\ offer[n].st = "answered"
    /\ offer[n].inc = inc[n]
    /\ offer' = [offer EXCEPT ![n] = NoOffer]
    /\ IF offer[n].ok \/ offer[n].lost
          THEN /\ copy' = [copy EXCEPT ![n] = NoCopy]
               /\ off' = [off EXCEPT ![n] = OffIdle]
          ELSE Abort(n)
    /\ UNCHANGED <<reg, req, regUp, inc, alive, wake, ask, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* No verdict (the offer or its answer is lost): the node asks again with the members frozen.
OfferLost(n) ==
    /\ alive[n] /\ off[n].phase = "Posting" /\ offer[n].st # "none"
    /\ used.lost < MaxLost
    /\ Spend("lost")
    /\ offer' = [offer EXCEPT ![n].st = "sent", ![n].ok = FALSE, ![n].lost = FALSE]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, copy, off, wake, ask, hb, committed, authGen, wa,
                   now, nextSave, doubleEver, lateRefusedEver, owed>>

-----------------------------------------------------------------------------
(* Demand and the wake *)

\* RequestOfflineLoad: demand (an approach, a join, a call-up, the lobby kept awake) aims a
\* directed load at node n. A fresh call-up reservation of another node stands.
Demand(n, callUp) ==
    /\ Offline /\ reg.owner = NoNode
    /\ regUp[n]
    /\ used.demands < MaxDemands
    /\ Spend("demands")
    /\ LET reserved == req.callUp /\ req.fresh /\ req.node # NoNode /\ regUp[req.node]
       IN  req' = IF reserved /\ req.node # n THEN req
                  ELSE [node |-> n, callUp |-> (reserved \/ callUp), fresh |-> TRUE]
    /\ UNCHANGED <<reg, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, doubleEver, lateRefusedEver, owed>>

\* OfflineLoadRequestTtl passes without the demand being re-asserted.
ReqExpires ==
    /\ req.fresh
    /\ req' = [req EXCEPT !.fresh = FALSE]
    /\ UNCHANGED <<reg, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The recovery claim. An offline row is handed out only to the node its fresh request names;
\* an unowned partition without a row goes to any node that asks (generic recovery). A node whose
\* voxel replica is behind asks for no generic claim for up to 120 s (SE-2326): the step is only
\* later. It still takes its directed loads (SE-2412).
Claim(n) ==
    /\ alive[n] /\ regUp[n]
    /\ wake[n].phase = "None" /\ copy[n].st = "none"
    /\ reg.owner = NoNode /\ reg.newest # NoSave
    /\ Offline => req.node = n /\ req.fresh
    /\ used.failedLoads <= MaxFailedLoads      \* RecoveryHeldBack: backoff, then quarantine
    /\ reg' = [reg EXCEPT !.owner = n, !.recovering = TRUE]
    /\ wake' = [wake EXCEPT ![n] = [phase |-> "Claimed", gen |-> reg.gen,
                                    save |-> reg.newest, w |-> 0]]
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, ask, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* LoadRecovery reads the save. One with an unpaid profile waits for a ready clock and then
\* asks for the wake frame; one without loads as it is.
WakeBegin(n) ==
    /\ alive[n] /\ wake[n].phase = "Claimed"
    /\ IF wake[n].save.profile = NoProfile
          THEN /\ wake' = [wake EXCEPT ![n].phase = "Ready"]
               /\ UNCHANGED ask
          ELSE /\ Ready(n)
               /\ wake' = [wake EXCEPT ![n].phase = "Asking"]
               /\ ask' = [ask EXCEPT ![n] = [st |-> "sent", frame |-> 0, gen |-> 0]]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, copy, off, offer, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* A fresh voxel sync pass reports the replica caught up, or the bounded wait expires.
\* A claim remains pending and can be lost throughout this wait.
VoxelFence(n) ==
    /\ alive[n] /\ wake[n].phase = "Ready"
    /\ \E result \in {"Drained", "Timeout"} : wake' = [wake EXCEPT ![n].phase = result]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, copy, off, offer, ask, hb, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The commit on the game thread: the profile is settled from its freeze frame to the wake
\* frame, and the entities are created. A staged load adopts them over several frames; this step
\* is its last slice and CompleteRecovery. Until then the node reports the claim at zero members
\* (SE-2311), which is why RegHeartbeat needs a copy.
WakeCommit(n) ==
    /\ alive[n] /\ wake[n].phase \in {"Drained", "Timeout"}
    /\ LET s == wake[n].save
           paid == IF s.profile = NoProfile THEN {} ELSE Settled(s.profile, wake[n].w)
       IN  /\ copy' = [copy EXCEPT ![n] = [gen |-> wake[n].gen, content |-> s.content \cup paid,
                                           st |-> "live"]]
           /\ doubleEver' = (doubleEver \/ (s.content \cap paid # {}))
    /\ wake' = [wake EXCEPT ![n] = NoWake]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, off, offer, ask, hb, committed, authGen, wa, now,
                   nextSave, used, lateRefusedEver, owed>>

\* An ordinary save of the live copy is catalogued: no profile, the compensated state. A save by
\* the owner of a claimed offline row ends the row (RegisterSave, SE-2339); its Recovering mark
\* stays until the heartbeat reports members.
NodeSave(n) ==
    /\ Simulating(n) /\ regUp[n] /\ Owns(n, copy[n].gen)
    /\ off[n].phase \in {"Idle", "Asking", "Fresh"}
    /\ used.saves < MaxSaves
    /\ Spend("saves")
    /\ reg' = [reg EXCEPT !.row = NoRow,
                          !.newest = [id |-> nextSave, gen |-> copy[n].gen,
                                      content |-> copy[n].content, profile |-> NoProfile]]
    /\ nextSave' = nextSave + 1
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, doubleEver, lateRefusedEver, owed>>

\* The owner's heartbeat reports the loaded partition with members: the offline row ends.
RegHeartbeat(n) ==
    /\ Holds(n) /\ regUp[n] /\ Owns(n, copy[n].gen)
    /\ reg # Loaded(reg)
    /\ reg' = Loaded(reg)
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* SettleOfflineRows: a row claimed long ago whose owner never reported members is dropped.
RegSettle ==
    /\ Offline /\ reg.owner # NoNode /\ ~req.fresh
    /\ reg' = [reg EXCEPT !.row = NoRow]
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The heartbeat's answer shows the node that the Registry does not record what it holds or
\* claims: it closes the stale copy and forgets the claim.
NodePurge(n) ==
    /\ alive[n]
    /\ \/ copy[n].st # "none" /\ ~Owns(n, copy[n].gen)
       \/ wake[n].phase # "None" /\ ~Owns(n, wake[n].gen)
    /\ copy' = [copy EXCEPT ![n] = IF ~Owns(n, copy[n].gen) THEN NoCopy ELSE @]
    /\ off' = [off EXCEPT ![n] = IF ~Owns(n, copy[n].gen) THEN OffIdle ELSE @]
    /\ wake' = [wake EXCEPT ![n] = IF ~Owns(n, wake[n].gen) THEN NoWake ELSE @]
    /\ ask' = [ask EXCEPT ![n] = IF off'[n].phase # "Asking" /\ wake'[n].phase # "Asking"
                                    THEN NoAsk ELSE @]
    /\ UNCHANGED <<reg, req, regUp, inc, alive, offer, hb, committed, authGen, wa, now, nextSave,
                   used, doubleEver, lateRefusedEver, owed>>

\* ReleaseFailedRecoveries: the node gives back a claim whose load failed. The Registry unowns
\* the partition at the next generation; the offline row stays. Failed loads back off and are
\* quarantined in the end (SE-1161), which also keeps the generation bounded here.
ReleaseFailed(n) ==
    /\ alive[n] /\ regUp[n]
    /\ reg.owner = n /\ copy[n].st = "none" /\ wake[n].phase = "None"
    /\ reg' = [reg EXCEPT !.owner = NoNode, !.gen = @ + 1]
    /\ Spend("failedLoads")
    /\ UNCHANGED <<req, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, doubleEver, lateRefusedEver, owed>>

-----------------------------------------------------------------------------
(* Failures *)

\* The node process dies. Its offer stays on the wire.
NodeCrash(n) ==
    /\ alive[n]
    /\ used.nodeCrashes < MaxNodeCrashes
    /\ Spend("nodeCrashes")
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ copy' = [copy EXCEPT ![n] = NoCopy]
    /\ off' = [off EXCEPT ![n] = OffIdle]
    /\ wake' = [wake EXCEPT ![n] = NoWake]
    /\ ask' = [ask EXCEPT ![n] = NoAsk]
    /\ hb' = [hb EXCEPT ![n] = NoBeat]
    /\ committed' = [committed EXCEPT ![n] = NoSample]
    /\ authGen' = [authGen EXCEPT ![n] = 0]
    /\ UNCHANGED <<reg, req, regUp, inc, offer, wa, now, nextSave, doubleEver, lateRefusedEver,
                   owed>>

\* The Registry gives up on the dead node: what it owned is unowned at the next generation.
\* The offline row stays.
RegNodeLost(n) ==
    /\ ~alive[n] /\ regUp[n]
    /\ regUp' = [regUp EXCEPT ![n] = FALSE]
    /\ reg' = IF reg.owner = n
                 THEN [reg EXCEPT !.owner = NoNode, !.gen = @ + 1]
                 ELSE reg
    /\ offer' = [offer EXCEPT ![n] = NoOffer]
    /\ UNCHANGED <<req, inc, alive, copy, off, wake, ask, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The node comes back as a new incarnation.
NodeRestart(n) ==
    /\ ~alive[n] /\ ~regUp[n]
    /\ alive' = [alive EXCEPT ![n] = TRUE]
    /\ regUp' = [regUp EXCEPT ![n] = TRUE]
    /\ inc' = [inc EXCEPT ![n] = @ + 1]
    /\ UNCHANGED <<reg, req, copy, off, offer, wake, ask, hb, committed, authGen, wa, now,
                   nextSave, used, doubleEver, lateRefusedEver, owed>>

\* The Gateway process restarts: the load request was not flushed yet.
GatewayCrash ==
    /\ used.gwCrashes < MaxGatewayCrashes
    /\ Spend("gwCrashes")
    /\ req' = NoReq
    /\ UNCHANGED <<reg, regUp, inc, alive, copy, off, offer, wake, ask, hb, committed, authGen,
                   wa, now, nextSave, doubleEver, lateRefusedEver, owed>>

-----------------------------------------------------------------------------

Init ==
    /\ \E n \in Nodes :
        /\ reg = [owner |-> n, gen |-> 1, recovering |-> FALSE, row |-> NoRow,
                  newest |-> [id |-> 1, gen |-> 1, content |-> {}, profile |-> NoProfile],
                  clock |-> [frame |-> 0, gen |-> 1]]
        /\ copy = [m \in Nodes |-> IF m = n THEN [gen |-> 1, content |-> {}, st |-> "live"]
                                   ELSE NoCopy]
    /\ req = NoReq
    /\ regUp = [n \in Nodes |-> TRUE]
    /\ inc = [n \in Nodes |-> 1]
    /\ alive = [n \in Nodes |-> TRUE]
    /\ off = [n \in Nodes |-> OffIdle]
    /\ offer = [n \in Nodes |-> NoOffer]
    /\ wake = [n \in Nodes |-> NoWake]
    /\ ask = [n \in Nodes |-> NoAsk]
    /\ hb = [n \in Nodes |-> NoBeat]
    /\ committed = [n \in Nodes |-> [frame |-> 0, gen |-> 1]]
    /\ authGen = [n \in Nodes |-> 1]
    /\ wa = [frame |-> 0, gen |-> 1, tickOf |-> <<>>]
    /\ now = 0
    /\ nextSave = 2
    /\ used = [freezes |-> 0, demands |-> 0, saves |-> 0, nodeCrashes |-> 0, gwCrashes |-> 0,
               waRestarts |-> 0, lost |-> 0, failedLoads |-> 0]
    /\ doubleEver = FALSE
    /\ lateRefusedEver = FALSE
    /\ owed = {}

NodeStep(n) ==
    \/ HbSend(n) \/ HbArrive(n) \/ WaAnswer(n)
    \/ BeginOffline(n) \/ AskReturns(n) \/ FreezeNow(n) \/ AskTimeout(n)
    \/ SaveCatalogued(n) \/ RegHandleOffer(n) \/ OfferReturns(n) \/ OfferLost(n)
    \/ Demand(n, TRUE) \/ Demand(n, FALSE) \/ Claim(n) \/ WakeBegin(n) \/ VoxelFence(n) \/ WakeCommit(n)
    \/ NodeSave(n) \/ RegHeartbeat(n) \/ NodePurge(n) \/ ReleaseFailed(n)
    \/ NodeCrash(n) \/ RegNodeLost(n) \/ NodeRestart(n)

Next ==
    \/ WaTick \/ WaCommit \/ WaRestart
    \/ ReqExpires \/ RegSettle \/ GatewayCrash
    \/ \E n \in Nodes : NodeStep(n)

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself. Failures, demand, the choice to go offline, the save
\* timer and the passing of time carry no fairness.
FairSpec ==
    /\ Spec
    /\ WF_vars(WaCommit) /\ WF_vars(RegSettle)
    /\ \A n \in Nodes :
        /\ WF_vars(HbSend(n)) /\ WF_vars(HbArrive(n)) /\ WF_vars(WaAnswer(n))
        /\ WF_vars(AskReturns(n)) /\ WF_vars(FreezeNow(n))
        /\ WF_vars(SaveCatalogued(n)) /\ WF_vars(RegHandleOffer(n)) /\ WF_vars(OfferReturns(n))
        /\ WF_vars(Claim(n)) /\ WF_vars(WakeBegin(n)) /\ WF_vars(VoxelFence(n)) /\ WF_vars(WakeCommit(n))
        /\ WF_vars(RegHeartbeat(n)) /\ WF_vars(NodePurge(n)) /\ WF_vars(ReleaseFailed(n))
        /\ WF_vars(RegNodeLost(n)) /\ WF_vars(NodeRestart(n))

\* No newly loaded copy before the voxel wait ends, even for directed loads.
ImportFenced == [][\A n \in Nodes :
    copy[n].st = "none" /\ copy'[n].st = "live" => wake[n].phase \in {"Drained","Timeout"}]_vars

NodeSymmetry == Permutations(Nodes)

-----------------------------------------------------------------------------
(* Properties *)

Samples == [frame : Frames, gen : 0..(MaxWaRestarts + 1)]
Saves == [id : Nat, gen : Nat, content : SUBSET Ticks, profile : Frames \cup {NoProfile}]

TypeOK ==
    /\ reg.owner \in Nodes \cup {NoNode} /\ reg.gen \in Nat /\ reg.recovering \in BOOLEAN
    /\ reg.row \in [save : Nat, by : Nodes \cup {NoNode}]
    /\ reg.newest \in Saves /\ reg.clock \in Samples
    /\ req \in [node : Nodes \cup {NoNode}, callUp : BOOLEAN, fresh : BOOLEAN]
    /\ regUp \in [Nodes -> BOOLEAN] /\ alive \in [Nodes -> BOOLEAN] /\ inc \in [Nodes -> Nat]
    /\ copy \in [Nodes -> [gen : Nat, content : SUBSET Ticks,
                           st : {"none", "live", "blocked", "frozen"}]]
    /\ off \in [Nodes -> [phase : {"Idle", "Asking", "Fresh", "Saving", "Posting"},
                          final : Saves]]
    /\ offer \in [Nodes -> [st : {"none", "sent", "answered"}, inc : Nat, gen : Nat, save : Nat,
                            ok : BOOLEAN, lost : BOOLEAN]]
    /\ wake \in [Nodes -> [phase : {"None", "Claimed", "Asking", "Ready", "Drained", "Timeout"}, gen : Nat,
                           save : Saves, w : Frames]]
    /\ ask \in [Nodes -> [st : {"none", "sent", "replied"}, frame : Frames,
                          gen : 0..(MaxWaRestarts + 1)]]
    /\ committed \in [Nodes -> Samples]
    /\ authGen \in [Nodes -> 0..(MaxWaRestarts + 1)]
    /\ wa.frame \in Frames /\ wa.gen \in 1..(MaxWaRestarts + 1) /\ Len(wa.tickOf) = wa.frame
    /\ now \in 0..MaxTicks /\ owed \subseteq Ticks
    /\ doubleEver \in BOOLEAN /\ lateRefusedEver \in BOOLEAN

\* S1. The partition runs on at most one node.
OneSimulating == Cardinality({n \in Nodes : alive[n] /\ copy[n].st \in {"live", "blocked"}}) <= 1

\* S2. A node that runs the partition is its owner in the Registry: a refused or abandoned
\*     freeze leaves the partition live and owned.
LiveIsOwned == \A n \in Nodes :
    alive[n] /\ copy[n].st \in {"live", "blocked"} => Owns(n, copy[n].gen)

\* S3. No tick is credited twice: a settled interval never overlaps time the copy lived through,
\*     and no interval is settled twice.
NoDoubleCredit == ~doubleEver

\* S4. No offline tick is skipped: once the partition is back and reported, its content holds
\*     every tick that passed while it was offline (those a World Authority restart lost aside).
NoSkippedTick == \A n \in Nodes :
    Simulating(n) /\ Owns(n, copy[n].gen) /\ ~Offline /\ ~reg.recovering
        => owed \subseteq copy[n].content

\* S5. The state of an offline partition is the Final of its row.
OfflineStateIsFinal == Offline /\ reg.owner = NoNode => reg.newest.id = reg.row.save

\* S6. A settled interval never runs backward.
WakeNotBeforeFreeze == \A n \in Nodes :
    wake[n].phase \in {"Ready", "Drained", "Timeout"} /\ wake[n].save.profile # NoProfile
        => wake[n].save.profile <= wake[n].w

\* S7. The clock a node holds is durable, and durable frames exist on the World Authority.
ClockIsDurable ==
    /\ reg.clock.frame <= wa.frame
    /\ \A n \in Nodes : committed[n].frame <= reg.clock.frame

\* S8. A late clock reply refuses no freeze and fails no wake (SE-2211).
NoLateRefusal == ~lateRefusedEver

\* S9. The durable clock never goes back.
ClockGrows == [][reg.clock.frame' >= reg.clock.frame]_vars

\* L1. An offline transition ends: the partition is offline, or back online on its owner.
FreezeEnds == \A n \in Nodes : off[n].phase # "Idle" ~> off[n].phase = "Idle"

\* L2. Frozen members do not stay frozen.
Unfreezes == \A n \in Nodes :
    copy[n].st \in {"blocked", "frozen"} ~> copy[n].st \in {"none", "live"}

\* L3. A claim ends: the partition is loaded, or the claim is gone.
WakeEnds == \A n \in Nodes : wake[n].phase # "None" ~> wake[n].phase = "None"

\* L4. A claimed offline row ends: loaded and reported, settled as ordinary, or unowned again.
ClaimSettles == Offline /\ reg.owner # NoNode ~> ~Offline \/ reg.owner = NoNode

=============================================================================
