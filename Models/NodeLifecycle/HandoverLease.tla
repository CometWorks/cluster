------------------------------ MODULE HandoverLease ------------------------------
(***************************************************************************)
(* The partition handover transaction of the cluster: one partition, the   *)
(* Registry's ownership row and handover records, the Gateway's handover   *)
(* flow and its reconciliation pass, and the transfer tables of the nodes. *)
(*                                                                         *)
(* This is Models/Handover/Handover.tla with the assumption "a node whose   *)
(* lease lapsed has stopped" taken out: a node can be cut off from the     *)
(* Gateway and run on (variables cut and stopped, actions Cut, Heal, Beat   *)
(* and Fence409), and SelfFence switches on the fix of NodeLifecycle F1.   *)
(* ../Handover/README.md maps the rest; README.md in this folder lists the *)
(* changes.                                                                *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Nodes,              \* regular nodes (model values)
    MaxTransfers,       \* handovers the Gateway may begin
    MaxNodeCrashes,     \* node process crashes in one behavior
    MaxGatewayCrashes,  \* Gateway (Registry) process crashes in one behavior
    MaxSpuriousFails,   \* reconciliation passes that fail for no visible reason (timeouts)
    LateImportFence,    \* TRUE: the SE-2235 fix (cluster PR 263). FALSE: main.
    RecoverReleases,    \* TRUE: proposed fix, see README finding F1. FALSE: main.
    CaptureFence,       \* TRUE: proposed fix, see README finding F2. FALSE: main.
    MaxCuts,            \* cuts of a node's link to the Gateway in one behavior
    SelfFence,          \* TRUE: a node stops simulating before its lease lapses (NodeLifecycle F1)
    LapseIsFinal        \* TRUE: a lapsed lease is Dead at once, no renewal (NodeLifecycle F3)

ASSUME /\ MaxTransfers \in Nat /\ MaxNodeCrashes \in Nat /\ MaxGatewayCrashes \in Nat
       /\ MaxSpuriousFails \in Nat
       /\ LateImportFence \in BOOLEAN /\ RecoverReleases \in BOOLEAN
       /\ CaptureFence \in BOOLEAN
       /\ MaxCuts \in Nat /\ SelfFence \in BOOLEAN /\ LapseIsFinal \in BOOLEAN

VARIABLES
    reg,            \* the Registry's durable state: ownership row, node rows, handover records
    grants,         \* transfer grants, in the Gateway's memory only
    gw,             \* the Gateway's running handover flow
    rc,             \* the Gateway's running reconciliation of one record
    alive,          \* node -> process is up
    epoch,          \* node -> epoch of its current incarnation
    live,           \* node -> generation at which it holds the partition as owner, 0 if it does not
    srcT,           \* node -> transfer -> its record as the transfer's source
    tgtT,           \* node -> transfer -> its record as the transfer's target
    msgs,           \* requests sent to nodes; never removed (late, duplicated, reordered)
    resps,          \* the newest answer to each kind of request
    nextEpoch,      \* next node epoch the Registry issues
    nextT,          \* next transfer id (a GUID in the code: never reused)
    nodeCrashes, gwCrashes, spurious,   \* failure budgets used
    thawedEver,     \* history: transfers whose source thawed
    committedEver,  \* history: transfers the Registry committed
    cut,            \* node -> its link to the Gateway is cut: no request, no heartbeat, no answer
    stopped,        \* node -> it stopped simulating by its own clock (SelfFence only)
    cuts            \* cuts used

vars == <<reg, grants, gw, rc, alive, epoch, live, srcT, tgtT, msgs, resps,
          nextEpoch, nextT, nodeCrashes, gwCrashes, spurious, thawedEver, committedEver,
          cut, stopped, cuts>>

T == 1..MaxTransfers
NoNode == "no node"

NoRec == [state |-> "None", src |-> NoNode, srcEpoch |-> 0, gen |-> 0, dst |-> NoNode,
          dstEpoch |-> 0, reconciled |-> FALSE, claimed |-> FALSE, fenced |-> FALSE]
GwIdle == [phase |-> "Idle", t |-> 0, clean |-> TRUE]
RcIdle == [act |-> "none", t |-> 0, todo |-> <<>>, sent |-> FALSE]

RequestTypes == {"capture", "prepare", "import", "commit", "discard", "thaw", "release"}

-----------------------------------------------------------------------------
(* Registry reads *)

NodeActive(n, e) == reg.node[n].epoch = e /\ reg.node[n].state = "Active"
NodeLive(n, e) == NodeActive(n, e) /\ reg.node[n].lease
OwnedAt(n, e, g) == reg.owner = [node |-> n, epoch |-> e, gen |-> g]
Incomplete == \E t \in T : reg.rec[t].state \in {"Begun", "Active"}

(* Registry writes are taken as durable when made (README, "Simplifications"). *)
SetReg(r) == reg' = r

\* The Registry with some fields of record t replaced.
WithRec(t, fields) == [reg EXCEPT !.rec[t] = fields @@ @]

-----------------------------------------------------------------------------
(* Requests and answers *)

\* A request is bound to the incarnation (node and epoch) it was sent to.
Req(type, t, to, e, g) == [type |-> type, t |-> t, to |-> to, ep |-> e, gen |-> g]

\* A new call forgets the answer to the previous call of the same kind.
Send(type, t, to, e, g) ==
    /\ msgs' = msgs \cup {Req(type, t, to, e, g)}
    /\ resps' = {r \in resps : ~(r.type = type /\ r.t = t /\ r.from = to)}

Answered(type, t, from, ok) == [type |-> type, t |-> t, from |-> from, ok |-> ok] \in resps

Reply(m, ok) ==
    resps' = {r \in resps : ~(r.type = m.type /\ r.t = m.t /\ r.from = m.to)}
                \cup {[type |-> m.type, t |-> m.t, from |-> m.to, ok |-> ok]}

-----------------------------------------------------------------------------
(* Nodes *)

Frozen(n) == \E t \in T : srcT[n][t] = "captured"
\* With SelfFence a node that is cut off stops by its own clock before its lease lapses
\* (NodeLifecycle, RegistryKnowsLive) and runs on only after an answered heartbeat (Beat).
Simulating(n) == alive[n] /\ live[n] > 0 /\ ~Frozen(n) /\ ~stopped[n]

\* ValidateGrant, as the Registry answers the target that presents a grant.
GrantValid(t, kind, n) ==
    /\ <<t, kind>> \in grants
    /\ reg.rec[t].dst = n
    /\ NodeActive(n, epoch[n])
    /\ LateImportFence => /\ ~reg.rec[t].fenced
                          /\ reg.rec[t].state \in {"Begun", "Active"}

\* A valid grant is used up; with the fix its presentation claims the transfer for the target.
UseGrant(t, kind) ==
    /\ grants' = grants \ {<<t, kind>>}
    /\ IF LateImportFence /\ ~reg.rec[t].claimed
          THEN SetReg(WithRec(t, [claimed |-> TRUE]))
          ELSE UNCHANGED reg

HCapture(m) ==
    LET n == m.to
        t == m.t
        fresh == srcT[n][t] = "none" /\ live[n] = m.gen /\ ~Frozen(n)
    IN  /\ m.type = "capture"
        /\ srcT' = IF fresh THEN [srcT EXCEPT ![n][t] = "captured"] ELSE srcT
        /\ Reply(m, fresh \/ srcT[n][t] = "captured")
        /\ UNCHANGED <<reg, grants, live, tgtT, thawedEver>>

HPrepare(m) ==
    LET n == m.to
        t == m.t
    IN  /\ m.type = "prepare"
        /\ IF GrantValid(t, "prepare", n)
              THEN /\ UseGrant(t, "prepare")
                   /\ tgtT' = IF tgtT[n][t] = "none"
                                 THEN [tgtT EXCEPT ![n][t] = "prepared"] ELSE tgtT
                   /\ Reply(m, tgtT[n][t] \in {"none", "prepared", "imported"})
              ELSE /\ Reply(m, FALSE)
                   /\ UNCHANGED <<reg, grants, tgtT>>
        /\ UNCHANGED <<live, srcT, thawedEver>>

HImport(m) ==
    LET n == m.to
        t == m.t
    IN  /\ m.type = "import"
        /\ IF GrantValid(t, "import", n)
              THEN /\ UseGrant(t, "import")
                   /\ tgtT' = IF tgtT[n][t] = "prepared"
                                 THEN [tgtT EXCEPT ![n][t] = "imported"] ELSE tgtT
                   /\ Reply(m, tgtT[n][t] \in {"prepared", "imported"})
              ELSE /\ Reply(m, FALSE)
                   /\ UNCHANGED <<reg, grants, tgtT>>
        /\ UNCHANGED <<live, srcT, thawedEver>>

\* The staged copy goes live at the committed generation.
HCommit(m) ==
    LET n == m.to
        t == m.t
    IN  /\ m.type = "commit"
        /\ IF tgtT[n][t] = "imported"
              THEN /\ tgtT' = [tgtT EXCEPT ![n][t] = "committed"]
                   /\ live' = [live EXCEPT ![n] = m.gen]
              ELSE UNCHANGED <<tgtT, live>>
        /\ Reply(m, tgtT[n][t] \in {"imported", "committed"})
        /\ UNCHANGED <<reg, grants, srcT, thawedEver>>

\* A discard of an unknown transfer is a no-op on main and leaves a tombstone with the fix.
HDiscard(m) ==
    LET n == m.to
        t == m.t
    IN  /\ m.type = "discard"
        /\ tgtT' = IF \/ tgtT[n][t] \in {"prepared", "imported"}
                      \/ tgtT[n][t] = "none" /\ LateImportFence
                      THEN [tgtT EXCEPT ![n][t] = "discarded"]
                      ELSE tgtT
        /\ Reply(m, tgtT[n][t] # "committed")
        /\ UNCHANGED <<reg, grants, live, srcT, thawedEver>>

\* Thaw answers without an error for an unknown, thawed or released transfer too. With
\* CaptureFence a thaw of an unknown transfer leaves a tombstone that refuses a later capture.
HThaw(m) ==
    LET n == m.to
        t == m.t
    IN  /\ m.type = "thaw"
        /\ IF srcT[n][t] = "captured"
              THEN /\ srcT' = [srcT EXCEPT ![n][t] = "thawed"]
                   /\ thawedEver' = thawedEver \cup {t}
              ELSE /\ srcT' = IF srcT[n][t] = "none" /\ CaptureFence
                                 THEN [srcT EXCEPT ![n][t] = "tombstone"] ELSE srcT
                   /\ UNCHANGED thawedEver
        /\ Reply(m, TRUE)
        /\ UNCHANGED <<reg, grants, live, tgtT>>

HRelease(m) ==
    LET n == m.to
        t == m.t
    IN  /\ m.type = "release"
        /\ IF srcT[n][t] = "captured"
              THEN /\ srcT' = [srcT EXCEPT ![n][t] = "released"]
                   /\ live' = [live EXCEPT ![n] = 0]
              ELSE UNCHANGED <<srcT, live>>
        /\ Reply(m, srcT[n][t] \in {"captured", "released"})
        /\ UNCHANGED <<reg, grants, tgtT, thawedEver>>

\* A request in flight reaches the incarnation it was sent to.
Deliver(m) ==
    /\ alive[m.to] /\ epoch[m.to] = m.ep /\ ~cut[m.to]
    /\ UNCHANGED <<gw, rc, alive, epoch, msgs, nextEpoch, nextT, nodeCrashes, gwCrashes,
                   spurious, committedEver, cut, stopped, cuts>>

OnCapture == \E m \in msgs : Deliver(m) /\ HCapture(m)
OnPrepare == \E m \in msgs : Deliver(m) /\ HPrepare(m)
OnImport == \E m \in msgs : Deliver(m) /\ HImport(m)
OnCommit == \E m \in msgs : Deliver(m) /\ HCommit(m)
OnDiscard == \E m \in msgs : Deliver(m) /\ HDiscard(m)
OnThaw == \E m \in msgs : Deliver(m) /\ HThaw(m)
OnRelease == \E m \in msgs : Deliver(m) /\ HRelease(m)

-----------------------------------------------------------------------------
(* The Gateway's handover flow (DirectGateway, the clientless fenced handover) *)

GwUnchanged == UNCHANGED <<rc, alive, epoch, live, srcT, tgtT, nextEpoch, nodeCrashes,
                           gwCrashes, spurious, thawedEver, cut, stopped, cuts>>

CanGrant(t) ==
    LET r == reg.rec[t]
    IN  /\ r.state \in {"Begun", "Active"}
        /\ reg.node[r.src].epoch = r.srcEpoch /\ reg.node[r.src].state # "Dead"
        /\ NodeActive(r.dst, r.dstEpoch)

GwBegin(s, d) ==
    LET t == nextT
        g == reg.owner.gen
    IN  /\ gw.phase = "Idle" /\ rc.act = "none"
        /\ nextT <= MaxTransfers
        /\ s # d
        /\ reg.owner.node = s
        /\ NodeActive(s, reg.owner.epoch)
        /\ reg.node[d].state = "Active"
        /\ ~Incomplete
        /\ SetReg([reg EXCEPT !.rec[t] =
                [NoRec EXCEPT !.state = "Begun", !.src = s, !.srcEpoch = reg.owner.epoch,
                              !.gen = g, !.dst = d, !.dstEpoch = reg.node[d].epoch]])
        /\ nextT' = nextT + 1
        /\ gw' = [phase |-> "Capture", t |-> t, clean |-> TRUE]
        /\ Send("capture", t, s, reg.owner.epoch, g)
        /\ UNCHANGED <<grants, committedEver>>
        /\ GwUnchanged

GwCaptured ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "Capture"
        /\ Answered("capture", t, r.src, TRUE)
        /\ CanGrant(t)
        /\ grants' = grants \cup {<<t, "prepare">>}
        /\ Send("prepare", t, r.dst, r.dstEpoch, r.gen)
        /\ gw' = [gw EXCEPT !.phase = "Prepare"]
        /\ UNCHANGED <<reg, nextT, committedEver>>
        /\ GwUnchanged

GwPrepared ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "Prepare"
        /\ Answered("prepare", t, r.dst, TRUE)
        /\ CanGrant(t)
        /\ grants' = grants \cup {<<t, "import">>}
        /\ Send("import", t, r.dst, r.dstEpoch, r.gen)
        /\ gw' = [gw EXCEPT !.phase = "Import"]
        /\ UNCHANGED <<reg, nextT, committedEver>>
        /\ GwUnchanged

\* registry.Activate
GwImported ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "Import"
        /\ Answered("import", t, r.dst, TRUE)
        /\ r.state = "Begun"
        /\ NodeActive(r.dst, r.dstEpoch)
        /\ OwnedAt(r.src, r.srcEpoch, r.gen)
        /\ SetReg(WithRec(t, [state |-> "Active"]))
        /\ gw' = [gw EXCEPT !.phase = "Commit"]
        /\ UNCHANGED <<grants, msgs, resps, nextT, committedEver>>
        /\ GwUnchanged

RegCommit(t) ==
    LET r == reg.rec[t]
    IN  [WithRec(t, [state |-> "Committed"]) EXCEPT
            !.owner = [node |-> r.dst, epoch |-> r.dstEpoch, gen |-> r.gen + 1]]

CanCommit(t) ==
    LET r == reg.rec[t]
    IN  /\ NodeActive(r.dst, r.dstEpoch)
        /\ OwnedAt(r.src, r.srcEpoch, r.gen)

\* registry.Commit: the commit point. The target is told afterwards.
GwCommit ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "Commit"
        /\ r.state = "Active"
        /\ CanCommit(t)
        /\ SetReg(RegCommit(t))
        /\ committedEver' = committedEver \cup {t}
        /\ Send("commit", t, r.dst, r.dstEpoch, r.gen + 1)
        /\ gw' = [gw EXCEPT !.phase = "TargetCommit"]
        /\ UNCHANGED <<grants, nextT>>
        /\ GwUnchanged

GwTargetCommitted ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "TargetCommit"
        /\ Answered("commit", t, r.dst, TRUE)
        /\ Send("release", t, r.src, r.srcEpoch, r.gen)
        /\ gw' = [gw EXCEPT !.phase = "Release"]
        /\ UNCHANGED <<reg, grants, nextT, committedEver>>
        /\ GwUnchanged

\* registry.FinalizeReconciliation
GwReleased ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "Release"
        /\ Answered("release", t, r.src, TRUE)
        /\ SetReg(WithRec(t, [reconciled |-> TRUE]))
        /\ gw' = GwIdle
        /\ UNCHANGED <<grants, msgs, resps, nextT, committedEver>>
        /\ GwUnchanged

\* After the commit a failure cleans up nothing: reconciliation finishes the handover.
GwGiveUpCommitted ==
    /\ gw.phase \in {"TargetCommit", "Release"}
    /\ gw' = GwIdle
    /\ UNCHANGED <<reg, grants, msgs, resps, nextT, committedEver>>
    /\ GwUnchanged

\* Any timeout, error answer or Registry refusal before the commit. The discard is sent only once
\* the capture was answered ("prepared"); the thaw always ("captured" is set before the call).
GwFail ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase \in {"Capture", "Prepare", "Import", "Commit"}
        /\ IF gw.phase = "Capture"
              THEN /\ Send("thaw", t, r.src, r.srcEpoch, r.gen)
                   /\ gw' = [gw EXCEPT !.phase = "CleanThaw"]
              ELSE /\ Send("discard", t, r.dst, r.dstEpoch, r.gen)
                   /\ gw' = [gw EXCEPT !.phase = "CleanDiscard"]
        /\ UNCHANGED <<reg, grants, nextT, committedEver>>
        /\ GwUnchanged

GwDiscardAcked ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "CleanDiscard"
        /\ Answered("discard", t, r.dst, TRUE)
        /\ Send("thaw", t, r.src, r.srcEpoch, r.gen)
        /\ gw' = [gw EXCEPT !.phase = "CleanThaw"]
        /\ UNCHANGED <<reg, grants, nextT, committedEver>>
        /\ GwUnchanged

\* The discard got no answer or an error. main thaws the source anyway. With the fix the Registry
\* fences the target if it has not presented a grant yet (FenceTarget); otherwise the source stays
\* frozen ("source-held") and reconciliation settles the handover.
GwDiscardFailed ==
    LET t == gw.t
        r == reg.rec[t]
        already == r.fenced \/ r.state = "Aborted"
        refused == r.claimed \/ r.state = "Committed"
    IN  /\ gw.phase = "CleanDiscard"
        /\ IF ~LateImportFence \/ already \/ ~refused
              THEN /\ Send("thaw", t, r.src, r.srcEpoch, r.gen)
                   /\ gw' = [gw EXCEPT !.phase = "CleanThaw", !.clean = FALSE]
                   /\ IF LateImportFence /\ ~already
                         THEN SetReg(WithRec(t, [fenced |-> TRUE]))
                         ELSE UNCHANGED reg
              ELSE /\ gw' = GwIdle
                   /\ UNCHANGED <<reg, msgs, resps>>
        /\ UNCHANGED <<grants, nextT, committedEver>>
        /\ GwUnchanged

\* registry.Abort, only when no cleanup call failed.
GwThawAcked ==
    LET t == gw.t
        r == reg.rec[t]
    IN  /\ gw.phase = "CleanThaw"
        /\ Answered("thaw", t, r.src, TRUE)
        /\ IF gw.clean /\ r.state \in {"Begun", "Active"} /\ OwnedAt(r.src, r.srcEpoch, r.gen)
              THEN SetReg(WithRec(t, [state |-> "Aborted"]))
              ELSE UNCHANGED reg
        /\ gw' = GwIdle
        /\ UNCHANGED <<grants, msgs, resps, nextT, committedEver>>
        /\ GwUnchanged

GwThawFailed ==
    /\ gw.phase = "CleanThaw"
    /\ gw' = GwIdle
    /\ UNCHANGED <<reg, grants, msgs, resps, nextT, committedEver>>
    /\ GwUnchanged

GwNext ==
    \/ \E s, d \in Nodes : GwBegin(s, d)
    \/ GwCaptured \/ GwPrepared \/ GwImported \/ GwCommit \/ GwTargetCommitted \/ GwReleased
    \/ GwGiveUpCommitted \/ GwFail \/ GwDiscardAcked \/ GwDiscardFailed \/ GwThawAcked
    \/ GwThawFailed

-----------------------------------------------------------------------------
(* Reconciliation (DirectGateway.ReconcileHandover and DecideReconciliation) *)

RcUnchanged == UNCHANGED <<grants, gw, alive, epoch, live, srcT, tgtT, nextEpoch, nextT,
                           nodeCrashes, gwCrashes, thawedEver, cut, stopped, cuts>>

Call(type, to, e, g) == [type |-> type, to |-> to, ep |-> e, gen |-> g]

\* Whether each side can answer a probe at all.
CanReachSrc(t) == LET r == reg.rec[t]
                  IN  r.src \in Nodes /\ alive[r.src] /\ epoch[r.src] = r.srcEpoch /\ ~cut[r.src]
                          /\ reg.node[r.src].epoch = r.srcEpoch
CanReachTgt(t) == LET r == reg.rec[t]
                  IN  r.dst \in Nodes /\ alive[r.dst] /\ epoch[r.dst] = r.dstEpoch /\ ~cut[r.dst]
                          /\ reg.node[r.dst].epoch = r.dstEpoch

\* One pass over record t. srcReach and tgtReach say whether the probe of each side was answered.
\* The probe reads the node's transfer record in the same step; the cleanup calls it leads to
\* are ordinary requests.
ReconcileStart(t, srcReach, tgtReach) ==
    LET r == reg.rec[t]
        s == r.src
        d == r.dst
        srcSt == IF srcReach THEN srcT[s][t] ELSE "unreachable"
        tgtSt == IF tgtReach THEN tgtT[d][t] ELSE "unreachable"
        srcNodeLive == NodeLive(s, r.srcEpoch)
        tgtNodeLive == NodeLive(d, r.dstEpoch)
        wait == (~srcReach /\ srcNodeLive) \/ (~tgtReach /\ tgtNodeLive)
        genCurrent == OwnedAt(s, r.srcEpoch, r.gen)
        tgtReady == tgtSt \in {"imported", "committed"}
        srcViable == (genCurrent /\ srcNodeLive) \/ srcSt \in {"captured", "thawed"}
        tgtOwnerLive == OwnedAt(d, r.dstEpoch, r.gen + 1) /\ tgtNodeLive
        act == IF r.state = "Committed"
                  THEN IF tgtReady \/ (tgtOwnerLive /\ tgtSt = "none")
                          THEN "complete" ELSE "recover"
                  ELSE IF ~genCurrent THEN "recover"
                  ELSE IF srcViable THEN "abort"
                  ELSE IF tgtReady THEN "complete"
                  ELSE "recover"
        discardOnAbort == tgtSt \in {"prepared", "imported", "committed"}
                              \/ (LateImportFence /\ tgtSt = "none")
        discardOnRecover == tgtSt \in {"prepared", "imported"}
                                \/ (LateImportFence /\ tgtSt = "none")
        discard == <<Call("discard", d, r.dstEpoch, r.gen)>>
        thaw == IF srcSt = "captured" \/ (CaptureFence /\ srcSt = "none")
                   THEN <<Call("thaw", s, r.srcEpoch, r.gen)>> ELSE <<>>
        \* main thaws the frozen source of a committed handover whose target is lost (F1). With
        \* the fix (SourceCleanup, PR 308) it releases it when the record is committed or the row
        \* is no longer the source's at the handover's generation.
        settleSource == IF RecoverReleases /\ (r.state = "Committed" \/ ~genCurrent)
                              /\ srcSt = "captured"
                           THEN <<Call("release", s, r.srcEpoch, r.gen)>> ELSE thaw
        todo == CASE act = "abort" ->
                        (IF discardOnAbort THEN discard ELSE <<>>) \o thaw
                  [] act = "recover" ->
                        (IF discardOnRecover THEN discard ELSE <<>>)
                        \o settleSource
                  [] act = "complete" ->
                        (IF tgtSt = "imported"
                            THEN <<Call("commit", d, r.dstEpoch, r.gen + 1)>> ELSE <<>>)
                        \o (IF srcSt \in {"captured", "thawed"}
                               THEN <<Call("release", s, r.srcEpoch, r.gen)>> ELSE <<>>)
        commitNow == act = "complete" /\ r.state # "Committed"
    IN  /\ gw.phase = "Idle" /\ rc.act = "none"
        /\ r.state \in {"Begun", "Active", "Committed"} /\ ~r.reconciled
        /\ srcReach => CanReachSrc(t)
        /\ tgtReach => CanReachTgt(t)
        /\ ~wait
        /\ IF commitNow
              THEN /\ CanCommit(t)
                   /\ SetReg(RegCommit(t))
                   /\ committedEver' = committedEver \cup {t}
              ELSE UNCHANGED <<reg, committedEver>>
        /\ rc' = [act |-> act, t |-> t, todo |-> todo, sent |-> FALSE]
        /\ UNCHANGED <<msgs, resps>>
        /\ RcUnchanged

\* A pass in which every probe that can be answered is answered.
Reconcile(t) == ReconcileStart(t, CanReachSrc(t), CanReachTgt(t)) /\ UNCHANGED spurious

\* A pass in which a probe of a running node times out. Counted: retries are bounded.
RcLossy(t) ==
    /\ spurious < MaxSpuriousFails
    /\ spurious' = spurious + 1
    /\ \E sr, tr \in BOOLEAN :
          /\ <<sr, tr>> # <<CanReachSrc(t), CanReachTgt(t)>>
          /\ ReconcileStart(t, sr, tr)

RcSend ==
    LET c == Head(rc.todo)
    IN  /\ rc.act # "none" /\ rc.todo # <<>> /\ ~rc.sent
        /\ Send(c.type, rc.t, c.to, c.ep, c.gen)
        /\ rc' = [rc EXCEPT !.sent = TRUE]
        /\ UNCHANGED <<reg, spurious, committedEver>>
        /\ RcUnchanged

RcAck ==
    LET c == Head(rc.todo)
    IN  /\ rc.act # "none" /\ rc.todo # <<>> /\ rc.sent
        /\ Answered(c.type, rc.t, c.to, TRUE)
        /\ rc' = [rc EXCEPT !.todo = Tail(rc.todo), !.sent = FALSE]
        /\ UNCHANGED <<reg, msgs, resps, spurious, committedEver>>
        /\ RcUnchanged

\* registry.Abort, FinalizeReconciliation or AbandonReconciliation, once every call was answered.
RcDone ==
    LET t == rc.t
        r == reg.rec[t]
        expected == IF r.state = "Committed"
                       THEN [node |-> r.dst, epoch |-> r.dstEpoch, gen |-> r.gen + 1]
                       ELSE [node |-> r.src, epoch |-> r.srcEpoch, gen |-> r.gen]
        released == IF reg.owner = expected
                       THEN [reg EXCEPT !.owner = [node |-> NoNode, epoch |-> 0, gen |-> @.gen + 1]]
                       ELSE reg
    IN  /\ rc.act # "none" /\ rc.todo = <<>>
        /\ CASE rc.act = "abort" ->
                    IF r.state \in {"Begun", "Active"} /\ OwnedAt(r.src, r.srcEpoch, r.gen)
                       THEN SetReg(WithRec(t, [state |-> "Aborted"]))
                       ELSE UNCHANGED reg
             [] rc.act = "complete" ->
                    SetReg(WithRec(t, [reconciled |-> TRUE]))
             [] rc.act = "recover" ->
                    SetReg([released EXCEPT
                        !.rec[t].state = IF @ = "Committed" THEN @ ELSE "Aborted",
                        !.rec[t].reconciled = TRUE])
        /\ rc' = RcIdle
        /\ UNCHANGED <<msgs, resps, spurious, committedEver>>
        /\ RcUnchanged

\* The pass fails because the call was refused or its node is down.
RcFailHard ==
    LET c == Head(rc.todo)
    IN  /\ rc.act # "none" /\ rc.todo # <<>> /\ rc.sent
        /\ ~alive[c.to] \/ epoch[c.to] # c.ep \/ cut[c.to] \/ Answered(c.type, rc.t, c.to, FALSE)
        /\ rc' = RcIdle
        /\ UNCHANGED <<reg, msgs, resps, spurious, committedEver>>
        /\ RcUnchanged

\* The pass fails on a timeout although the node is up. Counted: retries are bounded.
RcFailSpurious ==
    /\ rc.act # "none"
    /\ spurious < MaxSpuriousFails
    /\ spurious' = spurious + 1
    /\ rc' = RcIdle
    /\ UNCHANGED <<reg, msgs, resps, committedEver>>
    /\ RcUnchanged

-----------------------------------------------------------------------------
(* Failures and the node lifecycle, as far as the handover needs them *)

EnvUnchanged ==
    UNCHANGED <<grants, gw, rc, msgs, resps, nextT, spurious, thawedEver, committedEver>>
CutUnchanged == UNCHANGED <<cut, stopped, cuts>>

Cleared == [t \in T |-> "none"]

NodeCrash(n) ==
    /\ alive[n]
    /\ nodeCrashes < MaxNodeCrashes
    /\ nodeCrashes' = nodeCrashes + 1
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ live' = [live EXCEPT ![n] = 0]
    /\ srcT' = [srcT EXCEPT ![n] = Cleared]
    /\ tgtT' = [tgtT EXCEPT ![n] = Cleared]
    /\ stopped' = [stopped EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<reg, epoch, nextEpoch, gwCrashes, cut, cuts>>
    /\ EnvUnchanged

\* ExpireLeases: the node is Dead and its partition row is released at the next generation.
Expired(r, n) ==
    [r EXCEPT !.node[n].state = "Dead", !.node[n].lease = FALSE,
              !.owner = IF @.node = n /\ @.epoch = r.node[n].epoch
                           THEN [node |-> NoNode, epoch |-> 0, gen |-> @.gen + 1]
                           ELSE @]

\* The Registry's clock passes the lease of a node that stopped or is cut off. A node that runs
\* and is reachable keeps its lease. With LapseIsFinal a lapsed lease is a Dead node at once, for
\* every reader: there is no time between the lapse and the sweep.
LeaseLapse(n) ==
    /\ ~alive[n] \/ cut[n]
    /\ reg.node[n].epoch = epoch[n] /\ reg.node[n].state = "Active" /\ reg.node[n].lease
    /\ SetReg(IF LapseIsFinal THEN Expired(reg, n) ELSE [reg EXCEPT !.node[n].lease = FALSE])
    /\ stopped' = [stopped EXCEPT ![n] = SelfFence /\ alive[n]]
    /\ UNCHANGED <<alive, epoch, live, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes, cut, cuts>>
    /\ EnvUnchanged

Expire(n) ==
    /\ reg.node[n].state = "Active" /\ ~reg.node[n].lease
    /\ SetReg(Expired(reg, n))
    /\ UNCHANGED <<alive, epoch, live, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes>>
    /\ EnvUnchanged
    /\ CutUnchanged

\* A stopped node comes back as a new incarnation; its old epoch is expired on the way.
NodeRestart(n) ==
    /\ ~alive[n] /\ ~cut[n]
    /\ SetReg([Expired(reg, n) EXCEPT
                  !.node[n] = [epoch |-> nextEpoch, state |-> "Active", lease |-> TRUE]])
    /\ nextEpoch' = nextEpoch + 1
    /\ alive' = [alive EXCEPT ![n] = TRUE]
    /\ epoch' = [epoch EXCEPT ![n] = nextEpoch]
    /\ UNCHANGED <<live, srcT, tgtT, nodeCrashes, gwCrashes>>
    /\ EnvUnchanged
    /\ CutUnchanged

\* Recovery, reduced to its end: a live node claims the released row and loads the partition.
Recover(n) ==
    /\ reg.owner.node = NoNode
    /\ alive[n] /\ NodeLive(n, epoch[n]) /\ ~cut[n]
    /\ live[n] = 0
    /\ SetReg([reg EXCEPT !.owner = [node |-> n, epoch |-> epoch[n], gen |-> @.gen]])
    /\ live' = [live EXCEPT ![n] = reg.owner.gen]
    /\ UNCHANGED <<alive, epoch, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes>>
    /\ EnvUnchanged
    /\ CutUnchanged

\* The fenced-orphan purge: a node that learns from the Registry (heartbeat, refused save) that it
\* does not own the partition at its generation closes its copy.
FencedPurge(n) ==
    /\ alive[n] /\ live[n] > 0 /\ ~Frozen(n) /\ ~cut[n]
    /\ reg.owner # [node |-> n, epoch |-> epoch[n], gen |-> live[n]]
    /\ live' = [live EXCEPT ![n] = 0]
    /\ UNCHANGED <<reg, alive, epoch, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes>>
    /\ EnvUnchanged
    /\ CutUnchanged

\* A node's link to the Gateway is cut. The node runs on.
Cut(n) ==
    /\ ~cut[n]
    /\ cuts < MaxCuts
    /\ cuts' = cuts + 1
    /\ cut' = [cut EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<reg, alive, epoch, live, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes,
                   stopped>>
    /\ EnvUnchanged

Heal(n) ==
    /\ cut[n]
    /\ cut' = [cut EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<reg, alive, epoch, live, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes, cuts,
                   stopped>>
    /\ EnvUnchanged

\* The ownership heartbeat of a node that was cut off is answered: a lapsed lease that was not
\* swept yet is live again, a copy the Registry no longer has as the node's is closed (as in
\* FencedPurge), and a node that had stopped by itself runs on. With LapseIsFinal there is no
\* lapsed lease to renew: the node is Dead and Fence409 ends it.
Beat(n) ==
    /\ alive[n] /\ ~cut[n]
    /\ reg.node[n].epoch = epoch[n] /\ reg.node[n].state = "Active"
    /\ IF reg.node[n].lease THEN stopped[n] ELSE ~LapseIsFinal
    /\ SetReg([reg EXCEPT !.node[n].lease = TRUE])
    /\ live' = [live EXCEPT ![n] =
                    IF ~Frozen(n) /\ reg.owner # [node |-> n, epoch |-> epoch[n], gen |-> @]
                       THEN 0 ELSE @]
    /\ stopped' = [stopped EXCEPT ![n] = FALSE]
    /\ UNCHANGED <<alive, epoch, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes, cut, cuts>>
    /\ EnvUnchanged

\* A heartbeat of an incarnation the Registry has as Dead is answered 409: the node discards
\* what it holds without saving and exits.
Fence409(n) ==
    /\ alive[n] /\ ~cut[n]
    /\ reg.node[n].epoch # epoch[n] \/ reg.node[n].state = "Dead"
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ live' = [live EXCEPT ![n] = 0]
    /\ srcT' = [srcT EXCEPT ![n] = Cleared]
    /\ tgtT' = [tgtT EXCEPT ![n] = Cleared]
    /\ UNCHANGED <<reg, epoch, nextEpoch, nodeCrashes, gwCrashes>>
    /\ EnvUnchanged
    /\ CutUnchanged

\* The Gateway process dies and restarts: the Registry keeps its state, the grants and the running
\* flow are gone. Requests already sent to nodes stay in flight.
GatewayCrash ==
    /\ gwCrashes < MaxGatewayCrashes
    /\ gwCrashes' = gwCrashes + 1
    /\ grants' = {}
    /\ gw' = GwIdle
    /\ rc' = RcIdle
    /\ UNCHANGED <<reg, alive, epoch, live, srcT, tgtT, msgs, resps, nextEpoch, nextT,
                   nodeCrashes, spurious, thawedEver, committedEver, cut, stopped, cuts>>

-----------------------------------------------------------------------------

Init ==
    \E o \in Nodes :
        /\ reg = [owner |-> [node |-> o, epoch |-> 1, gen |-> 1],
                  node |-> [n \in Nodes |-> [epoch |-> 1, state |-> "Active", lease |-> TRUE]],
                  rec |-> [t \in T |-> NoRec]]
        /\ live = [n \in Nodes |-> IF n = o THEN 1 ELSE 0]
        /\ grants = {}
        /\ gw = GwIdle
        /\ rc = RcIdle
        /\ alive = [n \in Nodes |-> TRUE]
        /\ epoch = [n \in Nodes |-> 1]
        /\ srcT = [n \in Nodes |-> Cleared]
        /\ tgtT = [n \in Nodes |-> Cleared]
        /\ msgs = {}
        /\ resps = {}
        /\ nextEpoch = 2
        /\ nextT = 1
        /\ nodeCrashes = 0 /\ gwCrashes = 0 /\ spurious = 0
        /\ thawedEver = {} /\ committedEver = {}
        /\ cut = [n \in Nodes |-> FALSE] /\ cuts = 0
        /\ stopped = [n \in Nodes |-> FALSE]

Next ==
    \/ GwNext
    \/ OnCapture \/ OnPrepare \/ OnImport \/ OnCommit \/ OnDiscard \/ OnThaw \/ OnRelease
    \/ \E t \in T : Reconcile(t) \/ RcLossy(t)
    \/ RcSend \/ RcAck \/ RcDone \/ RcFailHard \/ RcFailSpurious
    \/ \E n \in Nodes : NodeCrash(n) \/ LeaseLapse(n) \/ Expire(n) \/ NodeRestart(n)
                            \/ Recover(n) \/ FencedPurge(n)
                            \/ Cut(n) \/ Heal(n) \/ Beat(n) \/ Fence409(n)
    \/ GatewayCrash

Spec == Init /\ [][Next]_vars

\* For safety runs only: the nodes are interchangeable.
NodeSymmetry == Permutations(Nodes)

\* Liveness: what the cluster keeps doing. Failures (crashes, timeouts, restarts) carry no fairness.
Fairness ==
    /\ WF_vars(GwNext)
    /\ WF_vars(OnCapture) /\ WF_vars(OnPrepare) /\ WF_vars(OnImport) /\ WF_vars(OnCommit)
    /\ WF_vars(OnDiscard) /\ WF_vars(OnThaw) /\ WF_vars(OnRelease)
    /\ \A t \in T : WF_vars(Reconcile(t))
    /\ WF_vars(RcSend) /\ WF_vars(RcAck) /\ WF_vars(RcDone) /\ WF_vars(RcFailHard)
    /\ \A n \in Nodes : WF_vars(LeaseLapse(n)) /\ WF_vars(Expire(n)) /\ WF_vars(FencedPurge(n))
                            /\ WF_vars(Heal(n)) /\ WF_vars(Beat(n)) /\ WF_vars(Fence409(n))

FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
(* Properties *)

RecStates == {"None", "Begun", "Active", "Committed", "Aborted"}

TypeOK ==
    /\ reg.owner.node \in Nodes \cup {NoNode} /\ reg.owner.gen \in Nat /\ reg.owner.epoch \in Nat
    /\ \A n \in Nodes : /\ reg.node[n].state \in {"Active", "Dead"}
                        /\ reg.node[n].lease \in BOOLEAN
                        /\ reg.node[n].epoch \in Nat
    /\ \A t \in T : /\ reg.rec[t].state \in RecStates
                    /\ reg.rec[t].reconciled \in BOOLEAN
                    /\ reg.rec[t].claimed \in BOOLEAN /\ reg.rec[t].fenced \in BOOLEAN
    /\ grants \subseteq T \X {"prepare", "import"}
    /\ gw.phase \in {"Idle", "Capture", "Prepare", "Import", "Commit", "TargetCommit", "Release",
                     "CleanDiscard", "CleanThaw"}
    /\ rc.act \in {"none", "abort", "complete", "recover"}
    /\ alive \in [Nodes -> BOOLEAN]
    /\ live \in [Nodes -> Nat]
    /\ \A n \in Nodes, t \in T : /\ srcT[n][t] \in {"none", "captured", "released", "thawed",
                                                    "tombstone"}
                                 /\ tgtT[n][t] \in {"none", "prepared", "imported", "committed",
                                                    "discarded"}
    /\ \A m \in msgs : m.type \in RequestTypes /\ m.t \in T /\ m.to \in Nodes
    /\ thawedEver \subseteq T /\ committedEver \subseteq T
    /\ cut \in [Nodes -> BOOLEAN] /\ stopped \in [Nodes -> BOOLEAN]

\* S1. At most one node simulates the partition.
OneSimulating == Cardinality({n \in Nodes : Simulating(n)}) <= 1

\* S2. A target's copy goes live only for a transfer the Registry committed.
CommitNeedsRegistry == \A n \in Nodes, t \in T : tgtT[n][t] = "committed" => t \in committedEver

\* S3. A transfer is never both committed and thawed: the source never thaws after the commit,
\* and a copy captured before the source ran on is never promoted.
NoThawAndCommit == thawedEver \cap committedEver = {}

\* S4. A node that simulates the partition is its owner in the Registry, at the same generation:
\* stale generations are fenced.
RegistryKnowsLive ==
    \A n \in Nodes : Simulating(n) => reg.owner = [node |-> n, epoch |-> epoch[n], gen |-> live[n]]

\* S5 (SE-2235). No target holds an imported copy of a transfer whose source thawed.
NoCopyAfterThaw == \A n \in Nodes, t \in T : t \in thawedEver => tgtT[n][t] # "imported"

\* S6. The partition's generation only grows.
GenerationGrows == [][reg'.owner.gen >= reg.owner.gen]_vars

\* L1. A handover that began is settled: aborted, or committed and finalized.
Settles ==
    \A t \in T : (reg.rec[t].state \in {"Begun", "Active", "Committed"} /\ ~reg.rec[t].reconciled)
                    ~> (reg.rec[t].state = "Aborted" \/ reg.rec[t].reconciled)

\* L2. A frozen source copy is thawed or released (or its node stops).
Unfreezes == \A n \in Nodes, t \in T : (srcT[n][t] = "captured") ~> (srcT[n][t] # "captured")

\* L3. A staged target copy is committed or discarded (or its node stops).
StagedResolves ==
    \A n \in Nodes, t \in T :
        (tgtT[n][t] \in {"prepared", "imported"}) ~> (tgtT[n][t] \notin {"prepared", "imported"})

=============================================================================
