------------------------------ MODULE WaLedger ------------------------------
(***************************************************************************)
(* The World Authority's money path: one payer account and one payee, the  *)
(* WA's banking handler behind the command ledger and the write-ahead      *)
(* journal, and what a regular node does around a debit: the blocking      *)
(* call, the reserve-first store saga, and the replica approval with a     *)
(* background settlement and clawback (store trades, and with              *)
(* wa.asyncCommands every balance change).                                 *)
(*                                                                         *)
(* README.md in this folder maps every variable and action to the design   *)
(* documents and to the code, and lists what is left out.                  *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, Sequences, TLC

CONSTANTS
    Nodes,          \* regular nodes (model values)
    OpsPerNode,     \* payments one node may start
    Mode,           \* "Sync": main, a balance change waits. "Async": wa.asyncCommands (SE-2193)
    Kinds,          \* payments a node may start: "Change", "Trade", "Saga"
    Start,          \* the payer's balance at the beginning
    Price,          \* amount of every payment
    MaxNodeCrashes, \* node process crashes in one behavior
    MaxWaCrashes,   \* World Authority crashes (each followed by its replacement) in one behavior
    MaxWaSwaps,     \* planned swaps of the World Authority onto its warm standby (SE-2096, SE-2155)
    MaxGwCrashes,   \* Gateway restarts that were not a Gateway swap: the command journal is lost
    MaxFailOpen,    \* answers the WA sends without the journal append (fail-open)
    MaxTimeouts,    \* blocking calls that give up before the answer (5 s in the code)
    Pipelined,      \* TRUE: several outbox entries in flight (SE-2204, not built). FALSE: one
    Rejournal,      \* TRUE: main since SE-2414, the WA appends again what a new Gateway lost. FALSE: before
    FailedIdRestarts, \* TRUE: a crashed node comes back on its own data root and journal. FALSE: node
                    \* control (SE-2499): a new id on an empty data root; the old journal is gone
    WaFinishesPayments, \* TRUE: PR 365, the WA runs a store payment's missing legs once its node's
                    \* epoch is gone, and refuses every later leg of it
    SameIdReconcile, \* TRUE: PR 365: a node reports its open payments at start (store-payment-
                    \* reconcile), and the WA finishes a payment of a live newer epoch only once that
                    \* epoch reported and did not list it. FALSE: no wait at all
    ReportRecharges \* TRUE: PR 365 at 95f7f345: a report that lists a blocking payment the WA refunded
                    \* charges the payer again (as debt if short) and lifts the credit's refusal; the
                    \* node sends its report before any leg

ASSUME /\ OpsPerNode \in Nat /\ Mode \in {"Sync", "Async"}
       /\ Kinds \subseteq {"Change", "Trade", "Saga"}
       /\ Start \in Nat /\ Price \in Nat \ {0}
       /\ MaxNodeCrashes \in Nat /\ MaxWaCrashes \in Nat /\ MaxFailOpen \in Nat
       /\ MaxTimeouts \in Nat
       /\ Pipelined \in BOOLEAN /\ Rejournal \in BOOLEAN
       /\ MaxWaSwaps \in Nat /\ MaxGwCrashes \in Nat
       /\ FailedIdRestarts \in BOOLEAN /\ WaFinishesPayments \in BOOLEAN /\ SameIdReconcile \in BOOLEAN /\ ReportRecharges \in BOOLEAN

VARIABLES
    wa,             \* the WA's memory: balances, store debt and the command ledger
    waSave,         \* the newest recoverable global save: a copy of wa
    journal,        \* the commands journaled since that save; gw: the Gateway holds the entry
    ver,            \* the WA's banking version; never repeats (the generation is its high half)
    msgs,           \* commands sent to the WA; never removed (late, duplicated, reordered)
    resp,           \* answers sent to the nodes; never removed
    alive,          \* node -> process is up
    kind,           \* payment -> what it is, "none" before it starts
    st,             \* payment -> "new", "wait" (the game thread waits for the WA) or "done"
    jr,             \* payment -> its entry in the node's store payment journal (durable)
    q,              \* node -> its WA outbox, in order, each entry with the answers it has (memory)
    rep,            \* node -> the payer's balance in its banking replica
    snapBal,        \* node -> the payer's balance in the last snapshot it applied
    applied,        \* node -> the banking version of that snapshot
    pend,           \* node -> its unconfirmed balance changes on top of the snapshot (SE-2193)
    held,           \* node -> its store payment holds (SE-1525)
    rel,            \* node -> settled changes and holds waiting for the snapshot that carries them
    reported,       \* history: payment -> what its caller was told
    orphan,         \* payments whose node's process died after they started (the WA's epoch check)
    recd,           \* nodes whose current epoch sent its store-payment-reconcile report to the WA
    recOpen,        \* node -> the payments that report listed as open
    nodeCrashes, waCrashes, waSwaps, gwCrashes, failOpens, timeouts     \* budgets used

vars == <<wa, waSave, journal, ver, msgs, resp, alive, kind, st, jr, q, rep, snapBal, applied,
          pend, held, rel, reported, orphan, recd, recOpen, nodeCrashes, waCrashes, waSwaps, gwCrashes, failOpens, timeouts>>

Ops == Nodes \X (1..OpsPerNode)
LegNames == {"reserve", "refund", "credit"}
Legs == Ops \X LegNames
Reqs == {"debit", "credit", "refund", "collect", "block"}
NoRes == [reserve |-> "?", refund |-> "?", credit |-> "?"]
Done == <<"done", "done">>
Min(a, b) == IF a < b THEN a ELSE b

RECURSIVE Sum(_, _)
Sum(f, S) == IF S = {} THEN 0 ELSE LET x == CHOOSE x \in S : TRUE IN f[x] + Sum(f, S \ {x})

-----------------------------------------------------------------------------
(* The World Authority *)

\* MyBankingSystemPatch.HandleCommand: whether the handler says yes, and what it does.
Ok(w, req) == req # "debit" \/ w.bal >= Price

Effect(w, req) ==
    CASE req = "debit" -> IF w.bal >= Price THEN [w EXCEPT !.bal = @ - Price] ELSE w
      [] req = "credit" -> [w EXCEPT !.payee = @ + Price]
      \* A credit to the payer first pays off its store debt (StoreDebt.Repay).
      [] req = "refund" -> LET repaid == Min(w.debt, Price)
                           IN  [w EXCEPT !.debt = @ - repaid, !.bal = @ + Price - repaid]
      \* "Collect": takes what is there and books the rest as store debt.
      [] req = "collect" -> LET taken == Min(w.bal, Price)
                            IN  [w EXCEPT !.bal = @ - taken, !.debt = @ + Price - taken]
      \* "Block": PR 365 refuses a leg the WA's completion left out; it moves nothing.
      [] OTHER -> w

\* GlobalCommandLedger: the result kept under the operation id.
Record(w, m, ok) == [w EXCEPT !.led[<<m.op, m.leg>>] = IF ok THEN m.req ELSE "no"]

AtGateway(j) == [i \in DOMAIN j |-> [j[i] EXCEPT !.gw = TRUE]]
LostByGateway(j) == [i \in DOMAIN j |-> [j[i] EXCEPT !.gw = FALSE]]

Answer(m, ok) == resp' = resp \cup {[op |-> m.op, leg |-> m.leg, ok |-> ok]}

\* ReceiveAtAuthority: runs a command once under its operation id, appends it to the journal and
\* answers. failOpen: the append was not acknowledged in time and the answer goes out without it.
WaHandle(m, failOpen) ==
    LET k == <<m.op, m.leg>> IN
    /\ m \in msgs
    /\ IF wa.led[k] # "none"
          THEN \* Known operation: the stored answer. A different payload is never answered.
               /\ ~failOpen
               /\ wa.led[k] \in {"no", m.req}
               /\ Answer(m, wa.led[k] # "no")
               /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, journal, ver, failOpens>>
          ELSE LET ok == Ok(wa, m.req) IN
               /\ wa' = Record(Effect(wa, m.req), m, ok)
               /\ ver' = IF ok THEN ver + 1 ELSE ver
               /\ IF failOpen
                     THEN /\ failOpens < MaxFailOpen
                          /\ failOpens' = failOpens + 1
                          /\ UNCHANGED journal
                     \* SE-2414: an append to a Gateway the WA has not appended to before is
                     \* refused (412), and the WA appends every entry since its save again in
                     \* the same batch.
                     ELSE /\ journal' = Append(AtGateway(journal),
                                               [op |-> m.op, leg |-> m.leg, req |-> m.req,
                                                ok |-> ok, gw |-> TRUE])
                          /\ UNCHANGED failOpens
               /\ Answer(m, ok)
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, waSave, msgs, alive, kind, st, jr, q, rep, snapBal, applied,
                   pend, held, rel,
                   reported, nodeCrashes, waCrashes, timeouts>>

\* WorldAuthorityPersistence: a global save is registered; the journal before it is not needed.
\* Also the save of a Gateway swap (Docs/Gateway/GatewaySwap.md), after which the new Gateway
\* process starts with an empty journal.
WaSave ==
    /\ waSave # wa \/ journal # <<>>
    /\ waSave' = wa
    /\ journal' = <<>>
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, ver, msgs, resp, alive, kind, st, jr, q, rep, snapBal,
                   applied, pend,
                   held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* GlobalCommandJournal.ReplayRestored: each journaled command runs through its handler again and
\* is recorded with the answer its node was given.
RECURSIVE Replay(_, _)
Replay(w, j) ==
    IF j = <<>> THEN w
    ELSE LET e == Head(j) IN Replay(Record(Effect(w, e.req), e, e.ok), Tail(j))

\* The WA dies and its replacement restores the save and replays the journal. One step: while no
\* WA runs, commands simply wait.
WaCrashStep ==
    /\ waCrashes < MaxWaCrashes
    /\ waCrashes' = waCrashes + 1
    /\ wa' = Replay(waSave, SelectSeq(journal, LAMBDA e : e.gw))
    \* The entries only the dead WA held are gone with it.
    /\ journal' = SelectSeq(journal, LAMBDA e : e.gw)
    /\ ver' = ver + 1
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, waSave, msgs, resp, alive, kind, st, jr, q, rep,
                   snapBal, applied,
                   pend, held, rel, reported, nodeCrashes, failOpens, timeouts>>

\* Docs/Gateway/WorldAuthoritySwap.md: the commands are frozen and settled, the WA writes its Final
\* global save, and the standby is promoted under a new generation, restores the Final and replays
\* the journal after it, which is empty. Frozen and resent commands are the same commands again.
\* A standby promoted because the WA's lease lapsed is WaCrash.
WaSwap ==
    /\ waSwaps < MaxWaSwaps
    /\ waSwaps' = waSwaps + 1
    /\ waSave' = wa
    /\ journal' = <<>>
    /\ ver' = ver + 1
    /\ UNCHANGED <<orphan, recd, recOpen, gwCrashes, wa, msgs, resp, alive, kind, st, jr, q, rep, snapBal, applied, pend,
                   held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* The Gateway process is replaced without a Gateway swap (a crash, a plain restart). Its journal
\* was in memory only (GlobalJournal.cs). Before SE-2414 the WA kept appending to the new process.
\* Since then the WA still holds its entries since the save, and its next append (WaHandle) or the
\* heartbeat that shows the new process (WaRejournal) brings them to it first; until then a
\* replacement finds none of them.
GwCrash ==
    /\ gwCrashes < MaxGwCrashes
    /\ gwCrashes' = gwCrashes + 1
    /\ journal' = IF Rejournal THEN LostByGateway(journal) ELSE <<>>
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, wa, waSave, ver, msgs, resp, alive, kind, st, jr, q, rep, snapBal, applied,
                   pend,
                   held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* SE-2414: the WA's heartbeat names the new Gateway process, and the WA appends its entries since
\* the save to it again (GlobalCommandJournal.GatewaySeen, Rejournal).
WaRejournal ==
    /\ \E i \in DOMAIN journal : ~journal[i].gw
    /\ journal' = AtGateway(journal)
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, ver, msgs, resp, alive, kind, st, jr, q, rep,
                   snapBal, applied, pend, held, rel, reported, nodeCrashes, waCrashes, failOpens,
                   timeouts>>

\* Replaces WaCrash in the configurations that check SE-2414 apart from its window: the WA does
\* not die between a Gateway restart and its next append (MainGatewayRestartWindow.cfg is that
\* window: what the WA journaled before the restart is lost then, as when both die at once).
WaCrash == WaCrashStep
WaCrashOutsideGwWindow == (\A i \in DOMAIN journal : journal[i].gw) /\ WaCrashStep

-----------------------------------------------------------------------------
(* A node's game thread *)

NodeOf(op) == op[1]
Cmd(op, leg, req) == [op |-> op, leg |-> leg, req |-> req]
Answers(op, leg) == {a \in resp : a.op = op /\ a.leg = leg}
Enqueue(n, op, w) == q' = [q EXCEPT ![n] = Append(@, [op |-> op, w |-> w, r |-> NoRes])]

CanStart(op, k) == /\ alive[NodeOf(op)] /\ st[op] = "new" /\ k \in Kinds
                   /\ kind' = [kind EXCEPT ![op] = k]

\* MyBankingSystemPatch.ChangeBalancePrefix without the outbox: the game thread waits for the WA.
StartChangeSync(op) ==
    /\ Mode = "Sync" /\ CanStart(op, "Change")
    /\ msgs' = msgs \cup {Cmd(op, "reserve", "debit")}
    /\ st' = [st EXCEPT ![op] = "wait"]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, resp, alive, jr, q, rep, snapBal,
                   applied, pend,
                   held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* The answer arrived: the caller gets it, and a yes is applied to the replica at once (SE-1488).
SyncChangeAnswer(op) ==
    LET n == NodeOf(op) IN
    /\ alive[n] /\ st[op] = "wait" /\ kind[op] = "Change"
    /\ \E a \in Answers(op, "reserve") :
          /\ reported' = [reported EXCEPT ![op] = IF a.ok THEN "yes" ELSE "no"]
          /\ rep' = IF a.ok /\ rep[n] >= Price THEN [rep EXCEPT ![n] = @ - Price] ELSE rep
    /\ st' = [st EXCEPT ![op] = "done"]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, jr, q,
                   snapBal, applied,
                   pend, held, rel, nodeCrashes, waCrashes, failOpens, timeouts>>

\* SendCommandCore: no answer in 5 s throws at the caller. The command may still reach the WA.
\* SE-2333: before the exception the node journals the command ("unanswered") and the outbox asks
\* again under its id, undoing it if it applied, as SagaTimeout does for a store reserve.
SyncChangeTimeout(op) ==
    LET n == NodeOf(op) IN
    /\ alive[n] /\ st[op] = "wait" /\ kind[op] = "Change"
    /\ timeouts < MaxTimeouts
    /\ timeouts' = timeouts + 1
    /\ jr' = [jr EXCEPT ![op] = "reserve"]
    /\ Enqueue(n, op, "abandonU")
    /\ reported' = [reported EXCEPT ![op] = "unknown"]
    /\ st' = [st EXCEPT ![op] = "done"]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind,
                   rep, snapBal,
                   applied, pend, held, rel, nodeCrashes, waCrashes, failOpens>>

\* MyBankingSystemPatch.ChangeAsync: decided against the replica less this node's holds, applied
\* to the replica with a pending delta, journaled and settled in the background.
StartChangeAsync(op) ==
    LET n == NodeOf(op) IN
    /\ Mode = "Async" /\ CanStart(op, "Change")
    /\ st' = [st EXCEPT ![op] = "done"]
    /\ IF rep[n] - held[n] >= Price
          THEN /\ rep' = [rep EXCEPT ![n] = @ - Price]
               /\ pend' = [pend EXCEPT ![n] = @ - Price]
               /\ jr' = [jr EXCEPT ![op] = "async"]
               /\ Enqueue(n, op, "async")
               /\ reported' = [reported EXCEPT ![op] = "yes"]
          ELSE /\ reported' = [reported EXCEPT ![op] = "no"]
               /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, rep, pend, jr, q>>
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, snapBal,
                   applied, held, rel,
                   nodeCrashes, waCrashes, failOpens, timeouts>>

\* SE-1525, both modes: StorePaymentHolds.TryHold approves a store trade against the replica, the
\* goods move, and StorePaymentJournal.CommitAsync journals the payment for the background.
StartTrade(op) ==
    LET n == NodeOf(op) IN
    /\ CanStart(op, "Trade")
    /\ st' = [st EXCEPT ![op] = "done"]
    /\ IF rep[n] - held[n] >= Price
          THEN /\ held' = [held EXCEPT ![n] = @ + Price]
               /\ jr' = [jr EXCEPT ![op] = "async"]
               /\ Enqueue(n, op, "async")
               /\ reported' = [reported EXCEPT ![op] = "yes"]
          ELSE /\ reported' = [reported EXCEPT ![op] = "no"]
               /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, held, jr, q>>
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, rep, snapBal,
                   applied, pend, rel,
                   nodeCrashes, waCrashes, failOpens, timeouts>>

\* WorldAuthority.md 6.2, StorePaymentScope with a change delegate (the replica does not cover the
\* price, or store.asyncPayments is off): the reserve is journaled, sent and waited for.
StartSaga(op) ==
    /\ Mode = "Sync" /\ CanStart(op, "Saga")
    /\ jr' = [jr EXCEPT ![op] = "reserve"]
    /\ msgs' = msgs \cup {Cmd(op, "reserve", "debit")}
    /\ st' = [st EXCEPT ![op] = "wait"]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, resp, alive, q, rep, snapBal,
                   applied, pend, held,
                   rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* The reserve was answered. Yes: the goods move and the credit is journaled (Commit), or the
\* goods leg fails and the reserve is refunded in the background (Dispose, Abandon). No: closed.
SagaAnswer(op, goods) ==
    LET n == NodeOf(op) IN
    /\ alive[n] /\ st[op] = "wait" /\ kind[op] = "Saga"
    /\ st' = [st EXCEPT ![op] = "done"]
    /\ \E a \in Answers(op, "reserve") :
          IF a.ok
             THEN IF goods
                     THEN /\ jr' = [jr EXCEPT ![op] = "commit"]
                          /\ Enqueue(n, op, "commit")
                          /\ reported' = [reported EXCEPT ![op] = "yes"]
                     ELSE /\ Enqueue(n, op, "abandonR")
                          /\ reported' = [reported EXCEPT ![op] = "no"]
                          /\ UNCHANGED jr
             ELSE /\ ~goods
                  /\ jr' = [jr EXCEPT ![op] = "closed"]
                  /\ reported' = [reported EXCEPT ![op] = "no"]
                  /\ UNCHANGED q
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, rep,
                   snapBal, applied,
                   pend, held, rel, nodeCrashes, waCrashes, failOpens, timeouts>>

\* SE-1226: no answer is not a refusal. The purchase is refused; the journal asks again in the
\* background and refunds the reserve if it applied.
SagaTimeout(op) ==
    LET n == NodeOf(op) IN
    /\ alive[n] /\ st[op] = "wait" /\ kind[op] = "Saga"
    /\ timeouts < MaxTimeouts
    /\ timeouts' = timeouts + 1
    /\ Enqueue(n, op, "abandonU")
    /\ reported' = [reported EXCEPT ![op] = "no"]
    /\ st' = [st EXCEPT ![op] = "done"]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, jr, rep,
                   snapBal, applied,
                   pend, held, rel, nodeCrashes, waCrashes, failOpens>>

-----------------------------------------------------------------------------
(* A node's outbox worker (WaOutbox.Loop, StorePaymentJournal.Settle and SettleAsync) *)

\* The leg the worker asks next for an entry, as <<operation id, command>>.
NextLeg(w, r, k) ==
    CASE w \in {"async", "asyncR"} ->
            IF r.reserve = "?" THEN <<"reserve", "debit">>
            ELSE IF r.reserve = "no" /\ r.refund = "?" THEN <<"refund", "collect">>
            ELSE IF k = "Trade" /\ r.credit = "?" THEN <<"credit", "credit">>
            ELSE Done
      [] w = "commit" -> IF r.credit = "?" THEN <<"credit", "credit">> ELSE Done
      [] w = "abandonR" -> IF r.refund = "?" THEN <<"refund", "refund">> ELSE Done
      [] w = "abandonU" ->
            IF r.reserve = "?" THEN <<"reserve", "debit">>
            ELSE IF r.reserve = "yes" /\ r.refund = "?" THEN <<"refund", "refund">>
            ELSE Done

Working(n) == alive[n] /\ q[n] # <<>>
HeadLeg(n) == LET h == Head(q[n]) IN NextLeg(h.w, h.r, kind[h.op])

\* Sends the leg. The set of commands never shrinks, which stands for every retry under the same id.
WorkerSend(n) ==
    /\ Working(n) /\ HeadLeg(n) # Done
    /\ (WaFinishesPayments /\ SameIdReconcile /\ ReportRecharges) => n \in recd
    /\ LET m == Cmd(Head(q[n]).op, HeadLeg(n)[1], HeadLeg(n)[2]) IN
          /\ m \notin msgs
          /\ msgs' = msgs \cup {m}
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, resp, alive, kind, st, jr, q, rep,
                   snapBal, applied,
                   pend, held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

WorkerAnswer(n) ==
    /\ Working(n) /\ HeadLeg(n) # Done
    \* 95f7f345: a restarted process takes answers only to what it sent after its report.
    /\ (WaFinishesPayments /\ SameIdReconcile /\ ReportRecharges) => n \in recd
    /\ \E a \in Answers(Head(q[n]).op, HeadLeg(n)[1]) :
          q' = [q EXCEPT ![n][1].r[HeadLeg(n)[1]] = IF a.ok THEN "yes" ELSE "no"]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, st, jr,
                   rep, snapBal,
                   applied, pend, held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* Every leg is answered: the entry is closed. A payment this process approved leaves a release
\* that waits for the snapshot with its effect; one found in the journal after a restart does not
\* (the pending delta and the hold went with the process).
WorkerDone(n) ==
    LET h == Head(q[n]) IN
    /\ Working(n) /\ HeadLeg(n) = Done
    /\ jr' = [jr EXCEPT ![h.op] = "closed"]
    /\ q' = [q EXCEPT ![n] = Tail(@)]
    /\ rel' = IF h.w = "async"
                 THEN [rel EXCEPT ![n] = @ \cup {[op |-> h.op, ver |-> ver]}]
                 ELSE rel
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, st, rep,
                   snapBal, applied,
                   pend,
                   held, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* SE-2204 as proposed: the worker need not wait for one entry's answers before it works on the
\* next. The model lets it take the entries in any order, each keeping the answers it has.
WorkerRotate(n) ==
    /\ Pipelined /\ alive[n] /\ Len(q[n]) > 1
    /\ q' = [q EXCEPT ![n] = Append(Tail(@), Head(@))]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, st, jr,
                   rep, snapBal, applied,
                   pend, held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

-----------------------------------------------------------------------------
(* A node's replica *)

\* MyBankingSystemPatch.ApplySnapshot and ReleasePending, StorePaymentHolds.Update. fresh: the WA's
\* current snapshot arrives (snapshots carry a sequence, so an older one is never applied after a
\* newer one). Releases end once the applied version carries them; the replica then shows the
\* snapshot plus what is still pending. A balance below zero is not applied (vanilla refuses it).
NodeRefresh(n, fresh) ==
    LET a == IF fresh THEN ver ELSE applied[n]
        sb == IF fresh THEN wa.bal ELSE snapBal[n]
        go == {x \in rel[n] : x.ver <= a}
        p == pend[n] + Price * Cardinality({x \in go : kind[x.op] = "Change"})
        shown == sb + p
    IN  /\ alive[n]
        /\ fresh \/ go # {}
        /\ applied' = [applied EXCEPT ![n] = a]
        /\ snapBal' = [snapBal EXCEPT ![n] = sb]
        /\ rel' = [rel EXCEPT ![n] = @ \ go]
        /\ pend' = [pend EXCEPT ![n] = p]
        /\ held' = [held EXCEPT ![n] = @ - Price * Cardinality({x \in go : kind[x.op] = "Trade"})]
        /\ rep' = IF (fresh \/ p # pend[n]) /\ shown >= 0 THEN [rep EXCEPT ![n] = shown] ELSE rep
        /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, alive, kind, st,
                       jr, q, reported,
                       nodeCrashes, waCrashes, failOpens, timeouts>>

-----------------------------------------------------------------------------
(* PR 365: the WA finishes a store payment whose node's epoch is gone *)

\* The req the completion runs for a leg, "keep" for a leg the WA already has, "block" for one it
\* refuses from now on. A trade (async): a clawback if its reserve was refused, then the credit.
\* A blocking saga: a refund of an admitted reserve with no credit.
CompletionReq(op, leg) ==
    LET L == wa.led
        r == L[<<op, "reserve">>] f == L[<<op, "refund">>] c == L[<<op, "credit">>]
    IN  IF L[<<op, leg>>] # "none" THEN "keep"
        ELSE CASE leg = "reserve" -> "block"
               [] leg = "refund" /\ kind[op] = "Trade" -> IF r = "no" THEN "collect" ELSE "block"
               [] leg = "refund" -> IF r = "debit" /\ c = "none" THEN "refund" ELSE "block"
               [] leg = "credit" /\ kind[op] = "Trade" -> "credit"
               [] OTHER -> "block"

CompletionLegs == <<"reserve", "refund", "credit">>

RECURSIVE RunCompletion(_, _, _)
RunCompletion(w, op, i) ==
    IF i > 3 THEN w
    ELSE LET leg == CompletionLegs[i]
             req == CompletionReq(op, leg)
             m == Cmd(op, leg, req)
         IN  RunCompletion(IF req = "keep" THEN w ELSE Record(Effect(w, req), m, req # "block"), op, i + 1)

CompletionEntries(op) ==
    [i \in 1..Cardinality({k \in 1..3 : CompletionReq(op, CompletionLegs[k]) # "keep"}) |->
        LET idx == CHOOSE x \in 1..3 :
                      /\ CompletionReq(op, CompletionLegs[x]) # "keep"
                      /\ Cardinality({y \in 1..x : CompletionReq(op, CompletionLegs[y]) # "keep"}) = i
            leg == CompletionLegs[idx]
            req == CompletionReq(op, leg)
        IN  [op |-> op, leg |-> leg, req |-> req, ok |-> req # "block", gw |-> TRUE]]

Reached(op) == \E leg \in LegNames : wa.led[<<op, leg>>] # "none"

WaComplete(op) ==
    LET n == NodeOf(op) IN
    /\ WaFinishesPayments /\ kind[op] \in {"Trade", "Saga"} /\ op \in orphan
    /\ Reached(op) /\ \E leg \in LegNames : wa.led[<<op, leg>>] = "none"
    /\ alive[n] => (SameIdReconcile => n \in recd /\ op \notin recOpen[n])
    /\ wa' = [RunCompletion(wa, op, 1) EXCEPT
                !.wr = IF CompletionReq(op, "refund") = "refund" THEN @ \cup {op} ELSE @]
    /\ journal' = AtGateway(journal) \o CompletionEntries(op)
    /\ ver' = ver + 1
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, waSave, msgs, resp, alive, kind, st, jr, q, rep, snapBal,
                   applied, pend, held, rel, reported, nodeCrashes, waCrashes, failOpens, timeouts>>

\* PR 365: after reading its journal at start, a node reports its epoch and its open payments; it
\* retries until the WA answers.
\* 95f7f345: a listed blocking payment the WA refunded is charged again (StoreDebt.Collect) and its
\* credit's refusal lifted; the answer to the old credit was for the dead process. Not journaled
\* in the model (the configurations that use it have no WA crash).
RECURSIVE Recharge(_, _)
Recharge(w, S) ==
    IF S = {} THEN w
    ELSE LET op == CHOOSE x \in S : TRUE IN
         Recharge([Effect(w, "collect") EXCEPT !.led[<<op, "refund">>] = "recharge",
                                              !.led[<<op, "credit">>] = "none", !.wr = @ \ {op}],
                  S \ {op})

NodeReport(n) ==
    LET listed == {op \in Ops : NodeOf(op) = n /\ jr[op] \in {"reserve", "commit", "async"}}
        back == IF ReportRecharges THEN {op \in listed : op \in wa.wr /\ jr[op] = "commit"} ELSE {}
    IN
    /\ WaFinishesPayments /\ SameIdReconcile /\ alive[n] /\ n \notin recd
    /\ recd' = recd \cup {n}
    /\ recOpen' = [recOpen EXCEPT ![n] = listed]
    /\ wa' = Recharge(wa, back)
    /\ ver' = IF back = {} THEN ver ELSE ver + 1
    /\ resp' = resp \ {a \in resp : a.op \in back /\ a.leg = "credit" /\ ~a.ok}
    /\ UNCHANGED <<orphan, waSwaps, gwCrashes, waSave, journal, msgs, alive, kind, st,
                   jr, q, rep, snapBal, applied, pend, held, rel, reported, nodeCrashes, waCrashes,
                   failOpens, timeouts>>

-----------------------------------------------------------------------------
(* Node crash and restart *)

NodeCrash(n) ==
    /\ alive[n]
    /\ nodeCrashes < MaxNodeCrashes
    /\ nodeCrashes' = nodeCrashes + 1
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ recd' = recd \ {n}
    /\ orphan' = orphan \cup {op \in Ops : NodeOf(op) = n /\ kind[op] # "none"}
    /\ q' = [q EXCEPT ![n] = <<>>]
    /\ pend' = [pend EXCEPT ![n] = 0]
    /\ held' = [held EXCEPT ![n] = 0]
    /\ rel' = [rel EXCEPT ![n] = {}]
    \* A call the game thread was waiting in dies with the process.
    /\ st' = [op \in Ops |-> IF NodeOf(op) = n /\ st[op] = "wait" THEN "done" ELSE st[op]]
    /\ UNCHANGED <<recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, kind, jr, rep, snapBal,
                   applied, reported,
                   waCrashes, failOpens, timeouts>>

\* StorePaymentJournal.Reconcile: the open entries of the journal, back in the outbox.
RECURSIVE Reconciled(_, _)
Reconciled(n, i) ==
    IF i > OpsPerNode THEN <<>>
    ELSE LET op == <<n, i>>
             item == CASE jr[op] = "reserve" -> <<[op |-> op, w |-> "abandonU", r |-> NoRes]>>
                       [] jr[op] = "commit" -> <<[op |-> op, w |-> "commit", r |-> NoRes]>>
                       [] jr[op] = "async" -> <<[op |-> op, w |-> "asyncR", r |-> NoRes]>>
                       [] OTHER -> <<>>
         IN  item \o Reconciled(n, i + 1)

\* The restarted node joins with the WA's current snapshot as its replica.
NodeRestart(n) ==
    /\ ~alive[n]
    /\ alive' = [alive EXCEPT ![n] = TRUE]
    /\ q' = [q EXCEPT ![n] = IF FailedIdRestarts THEN Reconciled(n, 1) ELSE <<>>]
    /\ jr' = IF FailedIdRestarts THEN jr
             ELSE [op \in Ops |-> IF NodeOf(op) = n /\ jr[op] \in {"reserve", "commit", "async"}
                                  THEN "lost" ELSE jr[op]]
    /\ rep' = [rep EXCEPT ![n] = wa.bal]
    /\ snapBal' = [snapBal EXCEPT ![n] = wa.bal]
    /\ applied' = [applied EXCEPT ![n] = ver]
    /\ UNCHANGED <<orphan, recd, recOpen, waSwaps, gwCrashes, wa, waSave, journal, ver, msgs, resp, kind, st, pend,
                   held, rel, reported,
                   nodeCrashes, waCrashes, failOpens, timeouts>>

-----------------------------------------------------------------------------

NoWa == [bal |-> Start, payee |-> 0, debt |-> 0, led |-> [k \in Legs |-> "none"], wr |-> {}]

Init ==
    /\ wa = NoWa /\ waSave = NoWa /\ journal = <<>> /\ ver = 1
    /\ msgs = {} /\ resp = {}
    /\ alive = [n \in Nodes |-> TRUE]
    /\ kind = [op \in Ops |-> "none"]
    /\ st = [op \in Ops |-> "new"]
    /\ jr = [op \in Ops |-> "none"]
    /\ q = [n \in Nodes |-> <<>>]
    /\ rep = [n \in Nodes |-> Start]
    /\ snapBal = [n \in Nodes |-> Start]
    /\ applied = [n \in Nodes |-> 1]
    /\ pend = [n \in Nodes |-> 0]
    /\ held = [n \in Nodes |-> 0]
    /\ rel = [n \in Nodes |-> {}]
    /\ reported = [op \in Ops |-> "none"]
    /\ orphan = {} /\ recd = {} /\ recOpen = [n \in Nodes |-> {}]
    /\ nodeCrashes = 0 /\ waCrashes = 0 /\ waSwaps = 0 /\ gwCrashes = 0
    /\ failOpens = 0 /\ timeouts = 0

Next ==
    \/ \E m \in msgs, f \in BOOLEAN : WaHandle(m, f)
    \/ WaSave
    \/ WaCrash
    \/ WaSwap
    \/ GwCrash
    \/ WaRejournal
    \/ \E op \in Ops :
          \/ StartChangeSync(op) \/ SyncChangeAnswer(op) \/ SyncChangeTimeout(op)
          \/ StartChangeAsync(op) \/ StartTrade(op)
          \/ StartSaga(op) \/ SagaTimeout(op)
          \/ \E goods \in BOOLEAN : SagaAnswer(op, goods)
    \/ \E n \in Nodes :
          \/ WorkerSend(n) \/ WorkerAnswer(n) \/ WorkerDone(n) \/ WorkerRotate(n)
          \/ \E fresh \in BOOLEAN : NodeRefresh(n, fresh)
          \/ NodeCrash(n) \/ NodeRestart(n) \/ NodeReport(n)
    \/ \E op \in Ops : WaComplete(op)

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself: the WA answers, the game thread takes its answer, the
\* outbox works, snapshots arrive, a dead node is started again. Crashes, fail-open answers,
\* timeouts and saves carry no fairness.
FairSpec ==
    /\ Spec
    /\ WF_vars(\E m \in msgs : WaHandle(m, FALSE))
    /\ \A op \in Ops : /\ WF_vars(SyncChangeAnswer(op))
                       /\ WF_vars(\E goods \in BOOLEAN : SagaAnswer(op, goods))
    /\ \A n \in Nodes : /\ WF_vars(WorkerSend(n)) /\ WF_vars(WorkerAnswer(n))
                        /\ WF_vars(WorkerDone(n))
                        /\ WF_vars(NodeRefresh(n, TRUE)) /\ WF_vars(NodeRestart(n))
    /\ \A op \in Ops : WF_vars(WaComplete(op))
    /\ \A n \in Nodes : WF_vars(NodeReport(n))

NodeSymmetry == Permutations(Nodes)

-----------------------------------------------------------------------------
(* Properties *)

Marks == {"none", "no", "debit", "credit", "refund", "collect", "block", "recharge"}

TypeOK ==
    /\ wa \in [bal : Int, payee : Nat, debt : Int, led : [Legs -> Marks], wr : SUBSET Ops]
    /\ waSave \in [bal : Int, payee : Nat, debt : Int, led : [Legs -> Marks], wr : SUBSET Ops]
    /\ journal \in Seq([op : Ops, leg : LegNames, req : Reqs, ok : BOOLEAN, gw : BOOLEAN])
    /\ ver \in Nat
    /\ msgs \subseteq [op : Ops, leg : LegNames, req : Reqs]
    /\ resp \subseteq [op : Ops, leg : LegNames, ok : BOOLEAN]
    /\ alive \in [Nodes -> BOOLEAN]
    /\ kind \in [Ops -> Kinds \cup {"none"}]
    /\ st \in [Ops -> {"new", "wait", "done"}]
    /\ jr \in [Ops -> {"none", "reserve", "commit", "async", "closed", "lost"}]
    /\ orphan \subseteq Ops /\ recd \subseteq Nodes /\ recOpen \in [Nodes -> SUBSET Ops]
    /\ \A n \in Nodes : \A i \in 1..Len(q[n]) :
          q[n][i] \in [op : Ops, w : {"async", "asyncR", "commit", "abandonR", "abandonU"},
                       r : [reserve : {"?", "yes", "no"}, refund : {"?", "yes", "no"},
                            credit : {"?", "yes", "no"}]]
    /\ rep \in [Nodes -> Nat] /\ snapBal \in [Nodes -> Int] /\ applied \in [Nodes -> Nat]
    /\ pend \in [Nodes -> Int] /\ held \in [Nodes -> Nat]
    /\ \A n \in Nodes : rel[n] \subseteq [op : Ops, ver : Nat]
    /\ reported \in [Ops -> {"none", "yes", "no", "unknown"}]

\* What the WA's ledger says a payment took from the payer, as balance or as debt.
ChargeIn(w, op) ==
    (IF w.led[<<op, "reserve">>] = "debit" THEN Price ELSE 0)
        + (IF w.led[<<op, "refund">>] = "collect" THEN Price ELSE 0)
        - (IF w.led[<<op, "refund">>] = "refund" THEN Price ELSE 0)
Charge(op) == ChargeIn(wa, op)

\* S1. No balance and no debt goes below zero.
NonNegative == wa.bal >= 0 /\ wa.debt >= 0

\* S2. The balances are what the ledger's entries add up to: money moves only by a recorded
\*     operation, and each operation id moves it once.
LedgerBalanced ==
    /\ wa.bal - wa.debt = Start - Sum([op \in Ops |-> Charge(op)], Ops)
    /\ wa.payee = Price * Cardinality({op \in Ops : wa.led[<<op, "credit">>] = "credit"})

\* S3. A payment is charged once at most, and never credited to the payer beyond its own debit.
ChargedOnce == \A op \in Ops : Charge(op) \in {0, Price}

\* S4. Callers are never told yes for more than the account held: of two debits that cannot both
\*     be covered, one wins.
OneWinner == Price * Cardinality({op \in Ops : reported[op] = "yes"}) <= Start

\* S5. A payment whose caller was told yes and whose settlement ended is charged in full, as
\*     balance or as debt, and a store trade's payee is paid.
Settled(op) == jr[op] = "closed" \/ (Mode = "Sync" /\ kind[op] = "Change" /\ st[op] = "done")
SettledIsCharged ==
    \A op \in Ops : reported[op] = "yes" /\ Settled(op) =>
        /\ Charge(op) = Price
        /\ kind[op] \in {"Trade", "Saga"} => wa.led[<<op, "credit">>] = "credit"

\* S6. A payment whose caller was told no, or got an exception, and whose settlement ended took
\*     nothing.
RefusedIsFree ==
    \A op \in Ops : reported[op] \in {"no", "unknown"} /\ st[op] = "done"
                    /\ jr[op] \in {"none", "closed"} => Charge(op) = 0

\* S7. No store debt. Every clawback breaks this on purpose: the configuration that expects the
\*     violation records how a refused optimistic debit ends.
NoDebt == wa.debt = 0

\* L1. Every journaled payment is settled and closed in the end.
Settles == \A op \in Ops : (jr[op] \in {"reserve", "commit", "async"}) ~> (jr[op] = "closed")

\* L2. In the end every replica shows the WA's balance, with nothing pending and nothing held.
Converged ==
    \A n \in Nodes : /\ alive[n] /\ q[n] = <<>> /\ rel[n] = {}
                     /\ pend[n] = 0 /\ held[n] = 0 /\ rep[n] = wa.bal
Converges == <>[]Converged

\* L3. A store payment one of whose legs reached the WA ends charged and credited, or neither
\*     (SE-2499, PR 365).
Finished(op) ==
    LET cr == wa.led[<<op, "credit">>] = "credit" IN
    (Charge(op) = Price /\ cr) \/ (Charge(op) = 0 /\ ~cr)
Completes == \A op \in Ops : (kind[op] \in {"Trade", "Saga"} /\ Reached(op)) ~> Finished(op)

=============================================================================
