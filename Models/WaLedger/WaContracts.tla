----------------------------- MODULE WaContracts -----------------------------
(***************************************************************************)
(* The World Authority's contract ledger: one contract, its acceptance     *)
(* (the non-player path: a mod or station code activates it) and its       *)
(* terminal transition (Finish or Fail) with the reward payment, as the    *)
(* blocking calls of main and as the outbox commands of wa.asyncCommands   *)
(* (SE-2201, SE-2209).                                                     *)
(*                                                                         *)
(* README.md in this folder maps every variable and action to the design   *)
(* documents and to the code, and lists what is left out.                  *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Nodes,          \* regular nodes (model values); each stands for one player too
    Mode,           \* "Sync": main. "Async": wa.asyncCommands
    WithAccept,     \* TRUE: starts as an offer every node holds. FALSE: starts accepted
    WaSweeps,       \* the WA's own timeout sweep may fail the contract
    MaxNodeCrashes, \* node process crashes in one behavior
    MaxWaCrashes,   \* World Authority crashes (each followed by its replacement) in one behavior
    MaxTimeouts,    \* blocking Accept calls that give up before the answer
    SettleJournal,  \* TRUE: main since SE-2334 (README finding F3). FALSE: main before it.
    SettleByOwner,  \* TRUE: proposed fix, see README finding F4. FALSE: the integration branch.
    LegIds,         \* TRUE: a replayed transition sends its reward leg under the same operation id
                    \* (SE-2334, and the integration branch's journaled legs). FALSE: a new one.
    SettleAfterJournal, \* TRUE: the SE-2209 fix (13f93601, PR 255, in 0.3.63): SettleGateEnd queues the
                       \* async settlement after the transition's legs are journaled.
    FailedIdRestarts,  \* TRUE: a crashed node comes back on its own data root and journal. FALSE: node
                       \* control (SE-2499): the Registry retires the failed id, a new id starts on an
                       \* empty data root, and the old journal is swept with the stopped folder.
    OrphanReplay       \* TRUE: the SE-2499 fix (se-2499-orphan-settlements): the WA keeps each admitted
                       \* settlement until its node ends it and has a live node replay one whose
                       \* origin epoch died.

ASSUME /\ Mode \in {"Sync", "Async"} /\ WithAccept \in BOOLEAN /\ WaSweeps \in BOOLEAN
       /\ MaxNodeCrashes \in Nat /\ MaxWaCrashes \in Nat /\ MaxTimeouts \in Nat
       /\ SettleJournal \in BOOLEAN /\ SettleByOwner \in BOOLEAN /\ LegIds \in BOOLEAN
       /\ SettleAfterJournal \in BOOLEAN /\ FailedIdRestarts \in BOOLEAN /\ OrphanReplay \in BOOLEAN

VARIABLES
    wa,             \* the WA's contract system and the command ledger's contract results (memory)
    waSave,         \* the newest recoverable global save: a copy of wa
    paid,           \* nodes whose reward payment the WA's banking applied (journaled: survives)
    payled,         \* reward legs the WA's banking handled, by message (one result per operation id)
    twice,          \* the WA's banking applied a node's reward a second time, under another id
    msgs,           \* commands sent to the WA; never removed (late, duplicated, reordered)
    resp,           \* answers sent to the nodes; never removed
    alive,          \* node -> process is up
    loc,            \* node -> its copy of the contract: "offer", "active" or "gone"
    cown,           \* node -> the player its copy names as the contract's owner
    st,             \* <<node, call>> -> "new", "wait" (the game thread waits), "pay" (the
                    \* transition waits for its reward leg) or "done"
    kindOf,         \* node -> the transition it ran or asked for: "Finish", "Fail" or "none"
    jr,             \* node -> its journaled settlement and reward leg (durable)
    q,              \* node -> its WA outbox, in order (memory)
    res,            \* node -> the answers its outbox worker has for the entry it works on
    reported,       \* history: <<node, call>> -> what the caller was told
    claim,          \* history: node -> the owner its copy named when it settled
    owner,          \* history: node -> the WA's acceptor when it admitted the node's settlement
    retired,        \* Registry: nodes whose settling epoch died (Dead, gone or a newer epoch)
    nodeCrashes, waCrashes, timeouts

vars == <<wa, waSave, paid, payled, twice, msgs, resp, alive, loc, cown, st, kindOf, jr, q, res, reported, claim,
          owner, retired,
          nodeCrashes, waCrashes, timeouts>>

NoNode == "no node"
Calls == Nodes \X {"acc", "set"}
Stored == Nodes \X {"acc", "wd", "set"}
NoRes == [set |-> "?", pay |-> "?"]

Cmd(n, t) == [n |-> n, t |-> t]
Ans(n, t, ok) == [n |-> n, t |-> t, ok |-> ok]

-----------------------------------------------------------------------------
(* The World Authority *)

\* ContractLedger.HandleCommand behind GlobalCommandLedger. Contract commands are "durable": the
\* answer waits for a global save that holds the result (WaSave releases it).
WaContract(m) ==
    LET k == <<m.n, m.t>> IN
    /\ m \in msgs /\ m.t \in {"acc", "wd", "set"}
    /\ wa.led[k] = "none"
    /\ LET ok == CASE m.t = "acc" -> wa.c = "offer"                      \* AcceptHere
                   [] m.t = "wd" -> wa.c = "active" /\ wa.acc = m.n      \* WithdrawHere
                   [] m.t = "set" -> /\ wa.c = "active"                  \* Settle
                                     /\ SettleByOwner => wa.acc = claim[m.n]
           c2 == CASE ~ok -> wa.c
                   [] m.t = "acc" -> "active"
                   [] m.t = "wd" -> "offer"
                   [] m.t = "set" -> "settled"
           a2 == CASE ~ok -> wa.acc
                   [] m.t = "acc" -> m.n
                   [] m.t = "wd" -> NoNode
                   [] m.t = "set" -> wa.acc
       IN  /\ wa' = [c |-> c2, acc |-> a2, by |-> IF ok /\ m.t = "set" THEN m.n ELSE wa.by,
                     led |-> [wa.led EXCEPT ![k] = IF ok THEN "yes" ELSE "no"],
                     aw |-> IF OrphanReplay /\ ok /\ m.t = "set" THEN wa.aw \cup {m.n} ELSE wa.aw]
           /\ owner' = IF ok /\ m.t = "set" THEN [owner EXCEPT ![m.n] = wa.acc] ELSE owner
    /\ UNCHANGED <<retired, cown, claim, waSave, paid, payled, twice, msgs, resp, alive, loc, st, kindOf, jr, q, res,
                   reported,
                   nodeCrashes, waCrashes, timeouts>>

\* A global save is registered: every result in it is answered (GlobalStateChannel.HeldResponses).
WaSave ==
    /\ waSave # wa
    /\ waSave' = wa
    /\ resp' = resp \cup {Ans(k[1], k[2], wa.led[k] = "yes") :
                              k \in {x \in Stored : x[2] # "wd" /\ wa.led[x] # "none"}}
    /\ UNCHANGED <<retired, cown, claim, wa, paid, payled, twice, msgs, alive, loc, st, kindOf, jr, q, res, reported, owner,
                   nodeCrashes,
                   waCrashes, timeouts>>

\* The reward: a banking credit, applied once per operation id and journaled at once (WaLedger).
WaPay(m) ==
    /\ m \in msgs /\ m.t \in {"pay", "repay"} /\ m \notin payled
    /\ payled' = payled \cup {m}
    /\ paid' = paid \cup {m.n}
    /\ twice' = (twice \/ m.n \in paid)
    /\ resp' = resp \cup {Ans(m.n, "pay", TRUE)}
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, msgs, alive, loc, st, kindOf, jr, q, res, reported,
                   owner,
                   nodeCrashes, waCrashes, timeouts>>

\* The WA's timeout sweep fails the contract in place (TrySettle on the WA, ranHere).
WaSweep ==
    /\ WaSweeps /\ wa.c = "active"
    /\ wa' = [wa EXCEPT !.c = "settled", !.by = NoNode]
    /\ UNCHANGED <<retired, cown, claim, waSave, paid, payled, twice, msgs, resp, alive, loc, st, kindOf, jr, q, res,
                   reported, owner,
                   nodeCrashes, waCrashes, timeouts>>

\* The WA dies; its replacement restores the save. Results that were not saved were not answered.
WaCrash ==
    /\ waCrashes < MaxWaCrashes
    /\ waCrashes' = waCrashes + 1
    /\ wa' = waSave
    /\ UNCHANGED <<retired, cown, claim, waSave, paid, payled, twice, msgs, resp, alive, loc, st, kindOf, jr, q, res,
                   reported, owner,
                   nodeCrashes, timeouts>>

-----------------------------------------------------------------------------
(* A node's game thread *)

Idle(n, call) == alive[n] /\ st[<<n, call>>] = "new"
Told(n, call, what) == reported' = [reported EXCEPT ![<<n, call>>] = what]
Ended(n, call) == st' = [st EXCEPT ![<<n, call>>] = "done"]
Enqueue(n, item) == q' = [q EXCEPT ![n] = Append(@, item)]

\* ContractLedger.Accept on main: the activation waits for the WA.
AcceptSync(n) ==
    /\ Mode = "Sync" /\ Idle(n, "acc") /\ loc[n] = "offer"
    /\ msgs' = msgs \cup {Cmd(n, "acc")}
    /\ st' = [st EXCEPT ![<<n, "acc">>] = "wait"]
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, resp, alive, loc, kindOf, jr, q, res, reported,
                   owner,
                   nodeCrashes, waCrashes, timeouts>>

AcceptAnswer(n) ==
    /\ alive[n] /\ st[<<n, "acc">>] = "wait"
    /\ \E a \in resp :
          /\ a.n = n /\ a.t = "acc"
          /\ Told(n, "acc", IF a.ok THEN "yes" ELSE "no")
          /\ loc' = IF a.ok THEN [loc EXCEPT ![n] = "active"] ELSE loc
          /\ cown' = IF a.ok THEN [cown EXCEPT ![n] = n] ELSE cown
    /\ Ended(n, "acc")
    /\ UNCHANGED <<retired, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, kindOf, jr, q, res, owner,
                   nodeCrashes,
                   waCrashes, timeouts>>

\* Unanswered after two attempts: refused here, and a Withdraw goes out in case the WA took it.
AcceptTimeout(n) ==
    /\ alive[n] /\ st[<<n, "acc">>] = "wait"
    /\ timeouts < MaxTimeouts
    /\ timeouts' = timeouts + 1
    /\ msgs' = msgs \cup {Cmd(n, "wd")}
    /\ Told(n, "acc", "no")
    /\ Ended(n, "acc")
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, resp, alive, loc, kindOf, jr, q, res, owner,
                   nodeCrashes,
                   waCrashes>>

\* SE-2201, ContractLedger.AcceptAsync: yes at once, the WA is asked from the outbox.
AcceptAsync(n) ==
    /\ Mode = "Async" /\ Idle(n, "acc") /\ loc[n] = "offer"
    /\ loc' = [loc EXCEPT ![n] = "active"]
    /\ cown' = [cown EXCEPT ![n] = n]
    /\ Enqueue(n, "acc")
    /\ Told(n, "acc", "yes")
    /\ Ended(n, "acc")
    /\ UNCHANGED <<retired, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, kindOf, jr, res, owner, nodeCrashes,
                   waCrashes, timeouts>>

\* ContractLedger.TrySettle on main, at the head of Finish or Fail: waits for the WA. An
\* unanswered settlement is asked again under its operation, so the wait has no timeout here. Since
\* SE-2334 the node journals the settlement before it asks.
SettleSync(n, k) ==
    /\ Mode = "Sync" /\ Idle(n, "set") /\ loc[n] = "active"
    /\ kindOf' = [kindOf EXCEPT ![n] = k]
    /\ claim' = [claim EXCEPT ![n] = cown[n]]
    /\ msgs' = msgs \cup {Cmd(n, "set")}
    /\ st' = [st EXCEPT ![<<n, "set">>] = "wait"]
    /\ jr' = IF SettleJournal THEN [jr EXCEPT ![n] = "open"] ELSE jr
    /\ UNCHANGED <<retired, cown, wa, waSave, paid, payled, twice, resp, alive, loc, q, res, reported, owner, nodeCrashes,
                   waCrashes, timeouts>>

\* Admitted: vanilla's transition runs here and pays the reward. Refused: another node settled.
\* A journaled settlement stays open until the transition's reward leg is answered (SettleEnd), so
\* a crash in between replays the transition; the leg goes again under the same operation id.
SettleAnswer(n) ==
    /\ alive[n] /\ st[<<n, "set">>] = "wait"
    /\ \E a \in resp :
          /\ a.n = n /\ a.t = "set"
          /\ Told(n, "set", IF a.ok THEN "yes" ELSE "no")
          /\ msgs' = IF a.ok /\ kindOf[n] = "Finish" THEN msgs \cup {Cmd(n, "pay")} ELSE msgs
          /\ LET paying == a.ok /\ kindOf[n] = "Finish" /\ jr[n] = "open"
             IN  /\ st' = [st EXCEPT ![<<n, "set">>] = IF paying THEN "pay" ELSE "done"]
                 /\ jr' = IF jr[n] = "open" /\ ~paying THEN [jr EXCEPT ![n] = "closed"] ELSE jr
    /\ loc' = [loc EXCEPT ![n] = "gone"]
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, resp, alive, kindOf, q, res, owner, nodeCrashes,
                   waCrashes,
                   timeouts>>

\* SE-2334: the reward leg was answered, the transition ends and its journal entry is closed.
SettlePaid(n) ==
    /\ alive[n] /\ st[<<n, "set">>] = "pay"
    /\ Ans(n, "pay", TRUE) \in resp
    /\ jr' = [jr EXCEPT ![n] = "closed"]
    /\ Ended(n, "set")
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, loc, kindOf, q, res, reported,
                   owner,
                   nodeCrashes, waCrashes, timeouts>>

\* SE-2209, ContractLedger.TrySettleAsync: the node predicts the WA's answer, journals the
\* settlement's gate ("settle", OpenSettleGate) and queues the ask on the outbox. Vanilla's
\* transition then runs on the game thread and journals its legs (SettleAsyncJournal).
SettleAsyncQueue(n, k) ==
    /\ Mode = "Async" /\ Idle(n, "set") /\ loc[n] = "active"
    /\ kindOf' = [kindOf EXCEPT ![n] = k]
    /\ claim' = [claim EXCEPT ![n] = cown[n]]
    /\ loc' = [loc EXCEPT ![n] = "gone"]
    /\ jr' = [jr EXCEPT ![n] = "gate"]
    /\ Enqueue(n, "set")
    /\ Told(n, "set", "yes")
    /\ st' = [st EXCEPT ![<<n, "set">>] = "legs"]
    /\ UNCHANGED <<retired, cown, wa, waSave, paid, payled, twice, msgs, resp, alive, res, owner, nodeCrashes, waCrashes,
                   timeouts>>

\* The transition ran and its reward leg is journaled with the gate (SettleGateEnd sets Journaled).
SettleAsyncJournal(n) ==
    /\ alive[n] /\ st[<<n, "set">>] = "legs"
    /\ jr' = [jr EXCEPT ![n] = "open"]
    /\ Ended(n, "set")
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, loc, kindOf, q, res, reported,
                   owner, nodeCrashes, waCrashes, timeouts>>

SettleAsync(n, k) == SettleAsyncQueue(n, k)

-----------------------------------------------------------------------------
(* A node's outbox worker *)

Working(n) == alive[n] /\ q[n] # <<>>

\* The message of a leg: a reward leg replayed with a new operation id is another command.
Leg(n, t) == IF t = "pay" /\ ~LegIds THEN Cmd(n, "repay") ELSE Cmd(n, t)

\* The command the worker needs answered next for its entry.
NextLeg(n) ==
    IF Head(q[n]) = "acc" THEN "acc"
    ELSE IF res[n].set = "?" THEN "set"
    ELSE IF res[n].set = "yes" /\ kindOf[n] = "Finish" /\ res[n].pay = "?" THEN "pay"
    ELSE "done"

WorkerSend(n) ==
    /\ Working(n) /\ NextLeg(n) # "done"
    \* With the fix the settlement is queued only by SettleGateEnd, after the legs are on disk.
    /\ (SettleAfterJournal /\ NextLeg(n) = "set") => jr[n] # "gate"
    /\ Leg(n, NextLeg(n)) \notin msgs
    /\ msgs' = msgs \cup {Leg(n, NextLeg(n))}
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, resp, alive, loc, st, kindOf, jr, q, res,
                   reported, owner,
                   nodeCrashes, waCrashes, timeouts>>

\* The acceptance was answered. A refusal takes it back: the offer returns (AcceptRefused).
WorkerAccepted(n) ==
    /\ Working(n) /\ Head(q[n]) = "acc"
    /\ \E a \in resp :
          /\ a.n = n /\ a.t = "acc"
          /\ loc' = IF ~a.ok /\ loc[n] = "active" THEN [loc EXCEPT ![n] = "offer"] ELSE loc
    /\ q' = [q EXCEPT ![n] = Tail(@)]
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, st, kindOf, jr, res, reported,
                   owner,
                   nodeCrashes, waCrashes, timeouts>>

\* The settlement or its reward leg was answered. The reward leg runs only behind an admitted
\* settlement (SettleGate.Guard).
WorkerAnswer(n) ==
    /\ Working(n) /\ NextLeg(n) \in {"set", "pay"}
    /\ \E a \in resp :
          /\ a.n = n /\ a.t = NextLeg(n)
          /\ res' = [res EXCEPT ![n][NextLeg(n)] = IF a.ok THEN "yes" ELSE "no"]
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, loc, st, kindOf, jr, q,
                   reported, owner,
                   nodeCrashes, waCrashes, timeouts>>

WorkerDone(n) ==
    /\ Working(n) /\ Head(q[n]) = "set" /\ NextLeg(n) = "done"
    /\ jr' = [jr EXCEPT ![n] = "closed"]
    /\ q' = [q EXCEPT ![n] = Tail(@)]
    /\ res' = [res EXCEPT ![n] = NoRes]
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, loc, st, kindOf, reported,
                   owner,
                   nodeCrashes, waCrashes, timeouts>>

-----------------------------------------------------------------------------
(* SE-2499: the WA replays a settlement whose node's epoch died *)

\* The WA's sweep found an admitted settlement whose origin epoch is not live and names a live
\* node; that node replays it under the same operation (RestoreSettlement, RetryUnanswered,
\* Reinstall). The command ledger answers the stored admission (it is in resp once saved) and the
\* reward leg goes under its derived id, so a leg already applied is answered, not paid again. Any
\* live node may take it, any number of times: rotation and a same-root restart race are covered.
\* The "Ended" report that lets the WA forget the entry is left out; an entry it keeps only allows
\* more replays, and the ledger answers those.
ReplayBy(r, n) ==
    /\ OrphanReplay /\ alive[r] /\ n \in wa.aw /\ n \in retired
    /\ Ans(n, "set", TRUE) \in resp /\ kindOf[n] = "Finish"
    /\ Leg(n, "pay") \notin msgs
    /\ msgs' = msgs \cup {Leg(n, "pay")}
    /\ UNCHANGED <<retired, cown, claim, wa, waSave, paid, payled, twice, resp, alive, loc, st, kindOf, jr, q, res,
                   reported, owner, nodeCrashes, waCrashes, timeouts>>

-----------------------------------------------------------------------------
(* The published ledger, crash and restart *)

\* What the WA's published ledger makes of a node's copy.
Seen(n) == CASE wa.c = "active" -> "active"
             [] wa.c = "settled" -> "gone"
             [] OTHER -> IF loc[n] = "active" THEN "offer" ELSE loc[n]

\* ContractLedger.Apply. A copy accepted or settled here a moment ago is left alone until the WA
\* answered (AcceptedHere, UnansweredSettlements, SettlesInFlight).
NodeRefresh(n) ==
    /\ alive[n] /\ q[n] = <<>>
    /\ \A call \in {"acc", "set"} : st[<<n, call>>] \notin {"wait", "pay", "legs"}
    /\ loc[n] # Seen(n)
    /\ loc' = [loc EXCEPT ![n] = Seen(n)]
    /\ cown' = [cown EXCEPT ![n] = wa.acc]
    /\ UNCHANGED <<retired, claim, wa, waSave, paid, payled, twice, msgs, resp, alive, st, kindOf, jr, q, res, reported,
                   owner,
                   nodeCrashes, waCrashes, timeouts>>

NodeCrash(n) ==
    /\ alive[n]
    /\ nodeCrashes < MaxNodeCrashes
    /\ nodeCrashes' = nodeCrashes + 1
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ retired' = retired \cup {n}
    /\ q' = [q EXCEPT ![n] = <<>>]
    /\ res' = [res EXCEPT ![n] = NoRes]
    /\ st' = [c \in Calls |-> IF c[1] = n /\ st[c] \in {"wait", "pay", "legs"} THEN "done" ELSE st[c]]
    /\ UNCHANGED <<cown, claim, wa, waSave, paid, payled, twice, msgs, resp, loc, kindOf, jr, reported, owner,
                   waCrashes,
                   timeouts>>

\* StorePaymentJournal.Reconcile restores an open settlement and its leg. A gate whose legs never
\* reached the disk is restored (RestoreSettleGate) but nothing asks about it: no leg is queued. The contract copies
\* come from the WA's ledger. Without FailedIdRestarts the node that starts is a new id on an empty
\* data root: it has no journal to reconcile (SE-2499).
NodeRestart(n) ==
    /\ ~alive[n]
    /\ alive' = [alive EXCEPT ![n] = TRUE]
    /\ q' = [q EXCEPT ![n] = IF FailedIdRestarts /\ jr[n] = "open" THEN <<"set">> ELSE <<>>]
    /\ jr' = IF FailedIdRestarts THEN jr ELSE [jr EXCEPT ![n] = "none"]
    /\ loc' = [loc EXCEPT ![n] = Seen(n)]
    /\ cown' = [cown EXCEPT ![n] = wa.acc]
    /\ UNCHANGED <<retired, claim, wa, waSave, paid, payled, twice, msgs, resp, st, kindOf, res, reported, owner,
                   nodeCrashes,
                   waCrashes, timeouts>>

-----------------------------------------------------------------------------

First == CHOOSE n \in Nodes : TRUE
NoWa == [c |-> IF WithAccept THEN "offer" ELSE "active",
         acc |-> IF WithAccept THEN NoNode ELSE First,
         by |-> NoNode,
         led |-> [k \in Stored |-> "none"], aw |-> {}]

Init ==
    /\ wa = NoWa /\ waSave = NoWa /\ paid = {} /\ payled = {} /\ twice = FALSE
    /\ msgs = {} /\ resp = {}
    /\ alive = [n \in Nodes |-> TRUE]
    /\ loc = [n \in Nodes |-> IF WithAccept THEN "offer" ELSE "active"]
    /\ cown = [n \in Nodes |-> IF WithAccept THEN NoNode ELSE First]
    /\ claim = [n \in Nodes |-> NoNode]
    /\ st = [c \in Calls |-> "new"]
    /\ kindOf = [n \in Nodes |-> "none"]
    /\ jr = [n \in Nodes |-> "none"]
    /\ q = [n \in Nodes |-> <<>>]
    /\ res = [n \in Nodes |-> NoRes]
    /\ reported = [c \in Calls |-> "none"]
    /\ owner = [n \in Nodes |-> NoNode]
    /\ retired = {}
    /\ nodeCrashes = 0 /\ waCrashes = 0 /\ timeouts = 0

Next ==
    \/ \E m \in msgs : WaContract(m) \/ WaPay(m)
    \/ WaSave \/ WaSweep \/ WaCrash
    \/ \E n \in Nodes :
          \/ AcceptSync(n) \/ AcceptAnswer(n) \/ AcceptTimeout(n) \/ AcceptAsync(n)
          \/ \E k \in {"Finish", "Fail"} : SettleSync(n, k) \/ SettleAsync(n, k)
          \/ SettleAnswer(n) \/ SettlePaid(n) \/ SettleAsyncJournal(n)
          \/ WorkerSend(n) \/ WorkerAccepted(n) \/ WorkerAnswer(n) \/ WorkerDone(n)
          \/ NodeRefresh(n) \/ NodeCrash(n) \/ NodeRestart(n)
          \/ \E r \in Nodes : ReplayBy(r, n)

Spec == Init /\ [][Next]_vars

\* The WA handles what arrives and saves while answers wait for a save; the game thread takes its
\* answer; the outbox works; the published ledger arrives; a dead node is started again.
FairSpec ==
    /\ Spec
    /\ WF_vars(\E m \in msgs : WaContract(m)) /\ WF_vars(\E m \in msgs : WaPay(m))
    /\ WF_vars(WaSave)
    /\ \A n \in Nodes :
          /\ WF_vars(AcceptAnswer(n)) /\ WF_vars(SettleAnswer(n)) /\ WF_vars(SettlePaid(n)) /\ WF_vars(SettleAsyncJournal(n))
          /\ WF_vars(WorkerSend(n)) /\ WF_vars(WorkerAccepted(n)) /\ WF_vars(WorkerAnswer(n))
          /\ WF_vars(WorkerDone(n)) /\ WF_vars(NodeRefresh(n)) /\ WF_vars(NodeRestart(n))
          /\ WF_vars(\E r \in Nodes : ReplayBy(r, n))

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ wa \in [c : {"offer", "active", "settled"}, acc : Nodes \cup {NoNode},
               by : Nodes \cup {NoNode}, led : [Stored -> {"none", "yes", "no"}], aw : SUBSET Nodes]
    /\ retired \subseteq Nodes
    /\ paid \subseteq Nodes /\ twice \in BOOLEAN
    /\ payled \subseteq [n : Nodes, t : {"pay", "repay"}]
    /\ msgs \subseteq [n : Nodes, t : {"acc", "wd", "set", "pay", "repay"}]
    /\ resp \subseteq [n : Nodes, t : {"acc", "set", "pay"}, ok : BOOLEAN]
    /\ alive \in [Nodes -> BOOLEAN]
    /\ loc \in [Nodes -> {"offer", "active", "gone"}]
    /\ st \in [Calls -> {"new", "wait", "pay", "legs", "done"}]
    /\ kindOf \in [Nodes -> {"none", "Finish", "Fail"}]
    /\ jr \in [Nodes -> {"none", "gate", "open", "closed"}]
    /\ \A n \in Nodes : \A i \in 1..Len(q[n]) : q[n][i] \in {"acc", "set"}
    /\ res \in [Nodes -> [set : {"?", "yes", "no"}, pay : {"?", "yes", "no"}]]
    /\ reported \in [Calls -> {"none", "yes", "no"}]
    /\ owner \in [Nodes -> Nodes \cup {NoNode}]
    /\ cown \in [Nodes -> Nodes \cup {NoNode}] /\ claim \in [Nodes -> Nodes \cup {NoNode}]

Admitted == {n \in Nodes : Ans(n, "set", TRUE) \in resp}

\* C1. One player at most is told that the contract is theirs. (At the WA the acceptor is one
\*     field; a withdrawn acceptance may be followed by another player's.)
OneAcceptor == Cardinality({n \in Nodes : reported[<<n, "acc">>] = "yes"}) <= 1

\* C2. One terminal transition at most is admitted: a contract is finished or failed once.
SettledOnce == Cardinality(Admitted) <= 1

\* C3. The reward is paid once at most, and only behind an admitted Finish.
PaidOnce == Cardinality(paid) <= 1 /\ ~twice
PaidIsAdmitted == \A n \in paid : n \in Admitted /\ kindOf[n] = "Finish"

\* C4. A settlement is admitted only from a copy that names the player the WA holds the contract
\*     for: the transition that pays runs on that copy.
SettledByAcceptor == \A n \in Nodes : n \in Admitted => owner[n] = claim[n]

\* L1. An admitted Finish is paid in the end.
AdmittedIsPaid == \A n \in Nodes : (n \in Admitted /\ kindOf[n] = "Finish") ~> (n \in paid)

\* L2. In the end every node's copy is what the WA's ledger says.
Agreed == \A n \in Nodes : alive[n] /\ q[n] = <<>> /\ loc[n] = Seen(n)
Agrees == <>[]Agreed

\* L3. In the end the WA holds the contract for a player only if that player was told yes.
NoOrphan == <>[](wa.c = "active" /\ WithAccept => reported[<<wa.acc, "acc">>] = "yes")

=============================================================================
