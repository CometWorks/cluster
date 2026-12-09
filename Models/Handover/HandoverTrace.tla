--------------------------- MODULE HandoverTrace ---------------------------
(***************************************************************************)
(* Trace validation: is a recorded handover a behavior of Handover.tla?    *)
(*                                                                         *)
(* HandoverTraceData is generated from a run's logs (Models/Traces): the   *)
(* Gateway's events in log order and, for each node whose log is there,    *)
(* that node's events in log order. Two logs are ordered against each      *)
(* other only where their timestamps are clearly apart: a node event       *)
(* carries the range of the Gateway cursor in which it may be consumed.    *)
(* A step of this specification is a step of the model that either is the  *)
(* next event of one log, or is one the logs do not show (a request sent,  *)
(* a failure, reconciliation's probe). TLC searches for a behavior that    *)
(* consumes every event. The run is accepted when it finds one, which it   *)
(* reports as a violation of NotAccepted.                                  *)
(*                                                                         *)
(* Models/Traces/README.md maps every event to its log line.               *)
(***************************************************************************)
EXTENDS Handover, HandoverTraceData

CONSTANT ZombieLapse    \* TRUE: a running node may lose its lease (a cut link). See Unlogged.

VARIABLES
    i,      \* Gateway events consumed
    j       \* node -> events of that node's log consumed

tvars == <<vars, i, j>>

\* The log line states a condition the model reaches without a step of its own.
Seen(condition) == condition /\ UNCHANGED vars

Src(t) == reg.rec[t].src
Dst(t) == reg.rec[t].dst
Flow(phase, t) == gw.phase = phase /\ gw.t = t

Gateway(ev) ==
    LET t == ev.t
    IN  CASE ev.e = "begun" -> nextT = t /\ \E s, d \in Nodes : GwBegin(s, d)
          [] ev.e = "captured" ->
                Seen(Flow("Capture", t) /\ Answered("capture", t, Src(t), TRUE))
          [] ev.e = "prepared" ->
                Seen(Flow("Prepare", t) /\ Answered("prepare", t, Dst(t), TRUE))
          [] ev.e = "imported" ->
                Seen(Flow("Import", t) /\ Answered("import", t, Dst(t), TRUE))
          [] ev.e = "active" -> Flow("Import", t) /\ GwImported
          [] ev.e = "committed" -> Flow("Commit", t) /\ GwCommit
          [] ev.e = "target-committed" -> Flow("TargetCommit", t) /\ GwTargetCommitted
          [] ev.e = "released" -> Flow("Release", t) /\ GwReleased
          [] ev.e = "discarded" ->
                Flow("CleanDiscard", t) /\ tgtT[Dst(t)][t] = "discarded" /\ GwDiscardAcked
          [] ev.e = "discard-not-found" -> Flow("CleanDiscard", t) /\ GwDiscardAcked
          [] ev.e = "source-thawed" ->
                Seen(Flow("CleanThaw", t) /\ Answered("thaw", t, Src(t), TRUE)
                        /\ srcT[Src(t)][t] = "thawed")
          [] ev.e = "source-released-stale" ->
                Seen(Flow("CleanThaw", t) /\ Answered("release", t, Src(t), TRUE)
                        /\ srcT[Src(t)][t] = "released")
          [] ev.e = "source-thaw-not-found" ->
                Seen(Flow("CleanThaw", t) /\ Answered(gw.call, t, Src(t), TRUE)
                        /\ srcT[Src(t)][t] \notin {"thawed", "released"})
          [] ev.e = "aborted" ->
                Flow("CleanThaw", t) /\ GwThawAcked /\ reg'.rec[t].state = "Aborted"
          [] ev.e = "source-held" -> Flow("CleanDiscard", t) /\ GwDiscardFailed /\ gw' = GwIdle
          [] ev.e = "restart-abort" -> rc.t = t /\ rc.act = "abort" /\ RcDone
          [] ev.e = "restart-complete" -> rc.t = t /\ rc.act = "complete" /\ RcDone
          [] ev.e = "restart-recover" -> rc.t = t /\ rc.act = "recover" /\ RcDone
          [] ev.e = "lease-expired" -> Expire(ev.n)

\* A handler's log line: the request is handled by this node and leaves the record as the phase says.
\* "recover" is the node's "recovery claimed" line for the partition.
Handled(n, ev) ==
    /\ ev.lo <= i /\ i <= ev.hi
    /\ IF ev.e = "recover" THEN Recover(n) ELSE
       \E m \in msgs :
        /\ m.to = n /\ m.t = ev.t /\ m.type = ev.e
        /\ Deliver(m)
        /\ CASE ev.e = "capture" -> HCapture(m) /\ srcT'[n][ev.t] = "captured"
             [] ev.e = "prepare" -> HPrepare(m) /\ tgtT'[n][ev.t] \in {"prepared", "imported"}
             [] ev.e = "import" -> HImport(m) /\ tgtT'[n][ev.t] = "imported"
             [] ev.e = "commit" -> HCommit(m) /\ tgtT'[n][ev.t] = "committed"
             [] ev.e = "release" -> HRelease(m) /\ srcT'[n][ev.t] = "released"
             [] ev.e = "discard" -> HDiscard(m)
             [] ev.e = "thaw" -> HThaw(m)

\* A handler step without a log line. A node whose log is there shows every change of its records.
Quiet(n) == n \in Logged => srcT'[n] = srcT[n] /\ tgtT'[n] = tgtT[n] /\ live'[n] = live[n]

\* Outside the Handover model, which takes a node whose lease lapsed as stopped (its README,
\* "Simplifications"): the Registry stops hearing from a node that runs on, as behind a cut region
\* link. With it a recorded run of that kind can still be followed up to the step where it leaves
\* the model's safety properties.
ZombieLeaseLapse(n) ==
    /\ ZombieLapse
    /\ alive[n]
    /\ reg.node[n].epoch = epoch[n] /\ reg.node[n].state = "Active" /\ reg.node[n].lease
    /\ SetReg([reg EXCEPT !.node[n].lease = FALSE])
    /\ UNCHANGED <<alive, epoch, live, srcT, tgtT, nextEpoch, nodeCrashes, gwCrashes>>
    /\ EnvUnchanged

Unlogged ==
    \/ GwCaptured \/ GwPrepared \/ GwFail \/ GwGiveUpCommitted \/ GwThawFailed
    \/ GwDiscardFailed /\ gw'.phase = "CleanThaw"
    \/ GwThawAcked /\ reg' = reg
    \/ \E m \in msgs :
          /\ Deliver(m)
          /\ \/ HCapture(m) \/ HPrepare(m) \/ HImport(m) \/ HCommit(m) \/ HDiscard(m)
             \/ HThaw(m) \/ HRelease(m)
          /\ Quiet(m.to)
    \/ \E t \in T : Reconcile(t) \/ RcLossy(t)
    \/ RcSend \/ RcAck \/ RcFailHard \/ RcFailSpurious
    \/ \E n \in Nodes : NodeCrash(n) \/ LeaseLapse(n) \/ Expire(n) \/ NodeRestart(n)
                            \/ FencedPurge(n) \/ ZombieLeaseLapse(n)
                            \/ (n \notin Logged /\ Recover(n))
    \/ GatewayCrash

Consumed(jj) ==
    LET Sum[ns \in SUBSET Nodes] ==
            IF ns = {} THEN 0 ELSE LET n == CHOOSE n \in ns : TRUE IN jj[n] + Sum[ns \ {n}]
    IN  Sum[Nodes]

\* Prints the longest prefix reached, so a rejected trace names the event it stopped at.
\* TLC registers are per worker: run with one worker.
Progress ==
    IF i' + Consumed(j') > TLCGet(1)
       THEN TLCSet(1, i' + Consumed(j')) /\ PrintT(<<"progress", i', j'>>)
       ELSE TRUE

TraceInit == Init /\ i = 0 /\ j = [n \in Nodes |-> 0] /\ TLCSet(1, 0)

TraceNext ==
    \/ /\ i < Len(GwTrace)
       /\ Gateway(GwTrace[i + 1])
       /\ i' = i + 1 /\ UNCHANGED j
       /\ Progress
    \/ \E n \in Nodes :
          /\ j[n] < Len(NodeTrace[n])
          /\ Handled(n, NodeTrace[n][j[n] + 1])
          /\ j' = [j EXCEPT ![n] = @ + 1] /\ UNCHANGED i
          /\ Progress
    \/ Unlogged /\ UNCHANGED <<i, j>>

TraceSpec == TraceInit /\ [][TraceNext]_tvars

\* Violated exactly when some behavior of the model consumes every event of every log.
NotAccepted == ~(i = Len(GwTrace) /\ \A n \in Nodes : j[n] = Len(NodeTrace[n]))

\* As a state constraint: only behaviors that stay inside the model's safety properties count.
\* A trace that is accepted without it and rejected with it shows the run itself breaking one.
Safe ==
    /\ OneSimulating /\ CommitNeedsRegistry /\ NoThawAndCommit /\ RegistryKnowsLive
    /\ NoCopyAfterThaw

\* TLC checks an invariant also on a state the constraint discards, so the safety pass uses this.
NotAcceptedSafely == NotAccepted \/ ~Safe

=============================================================================
