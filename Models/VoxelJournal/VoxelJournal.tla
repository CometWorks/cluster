----------------------------- MODULE VoxelJournal -----------------------------
EXTENDS Integers, Sequences

CONSTANTS Dedup, InstallBase, RestoreWa, Coalesce, Crash, Limit
Nodes == 1..2
Cells == 1..3
Pristine == [c \in Cells |-> 0]
\* A forced publish, a foreign overlapping write, a larger write and a reset.
\* 5 has a different operation id but repeats the settled read of 1.
Box(i) == CASE i \in {1,5} -> {1,2} [] i = 2 -> {2,3}
             [] i = 3 -> Cells [] i = 4 -> {1,2}
Value(i) == IF i = 4 THEN 0 ELSE IF i = 5 THEN 1 ELSE i
Write(s, i) == [c \in Cells |-> IF c \in Box(i) THEN Value(i) ELSE s[c]]
Empty == [at |-> 0, data |-> Pristine]
VARIABLES outbox, history, stubs, durable, base, cut, wa, gen, row,
          replica, reported, serving, regenerated, fence, imported
vars == <<outbox, history, stubs, durable, base, cut, wa, gen, row,
          replica, reported, serving, regenerated, fence, imported>>
LastSeq == Len(history)
Seen == {history[i] : i \in 1..LastSeq}
Init ==
    /\ outbox = [n \in Nodes |-> {}]
    /\ history = <<>> /\ stubs = {} /\ durable = 0 /\ base = Empty /\ cut = 0
    /\ wa = Empty /\ gen = 1 /\ row = [generation |-> 1, basis |-> 0, tail |-> 0]
    /\ replica = [n \in Nodes |-> Empty] /\ reported = [n \in Nodes |-> 0]
    /\ serving = {} /\ regenerated = {}
    /\ fence = -1 /\ imported = [at |-> -1, timeout |-> FALSE]

\* Full history is an oracle. Cut and stubbed entries are inaccessible to replay.
RECURSIVE Replay(_,_,_,_)
Replay(s, first, last, omit) ==
    IF first > last THEN s
    ELSE Replay(IF first \in omit THEN s ELSE Write(s, history[first]),
                first+1, last, omit)
Truth == Replay(Pristine, 1, LastSeq, {})
Covered(a,b) == {i \in a..b : history[i] # 4 /\
    \E j \in (i+1)..b : (Coalesce \/ history[j] = 4) /\ Box(history[i]) \subseteq Box(history[j])}
Apply(s, last, batch) ==
    LET first == s.at+1
        skip == IF batch /\ Coalesce THEN Covered(first,last) ELSE {}
    IN [at |-> last, data |-> Replay(s.data, first, last, stubs \cup skip)]

Publish(n,i) ==
    /\ LastSeq < Limit /\ i \notin Seen
    /\ (i \in {n} \/ (n = 1 /\ i = 5 /\ ~Dedup /\ 1 \in Seen))
    /\ outbox' = [outbox EXCEPT ![n] = @ \cup {i}]
    /\ UNCHANGED <<history, stubs, durable, base, cut, wa, gen, row, replica,
                    reported, serving, regenerated, fence, imported>>

\* Retried messages stay in the outbox. Append accepts each operation id once.
Accept(i) ==
    /\ LastSeq < Limit /\ i \in ({3,4} \cup UNION {outbox[n] : n \in Nodes}) \ Seen
    /\ history' = Append(history,i)
    /\ UNCHANGED <<outbox, stubs, durable, base, cut, wa, gen, row, replica,
                    reported, serving, regenerated, fence, imported>>

Persist ==
    /\ durable < LastSeq /\ durable' = LastSeq
    \* A crash or an old journal can leave the covered payload on disk.
    /\ stubs' \in {stubs, stubs \cup Covered(cut+1,LastSeq)}
    /\ UNCHANGED <<history, outbox, base, cut, wa, gen, row, replica,
                    reported, serving, regenerated, fence, imported>>

\* A missing WA storage may have queued journal writes, but it has no
\* usable watermark for compaction. A generated replacement starts pristine.
UnloadWa ==
    /\ wa.at >= 0 /\ wa' = [at |-> -1, data |-> Pristine]
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, gen, row,
                    replica, reported, serving, regenerated, fence, imported>>
AppearWa ==
    /\ wa.at = -1
    /\ wa' = IF RestoreWa THEN base ELSE [at |-> LastSeq, data |-> Pristine]
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, gen, row,
                    replica, reported, serving, regenerated, fence, imported>>
ApplyWa ==
    /\ wa.at >= 0 /\ wa.at < LastSeq /\ wa' = Apply(wa, LastSeq, FALSE)
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, gen, row,
                    replica, reported, serving, regenerated, fence, imported>>
Report ==
    /\ wa.at >= base.at /\ wa.at >= LastSeq
    /\ (gen > row.generation \/ (base.at >= row.basis /\ wa.at >= row.tail))
    /\ row' = [generation |-> gen, basis |-> base.at, tail |-> wa.at]
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, wa, gen,
                    replica, reported, serving, regenerated, fence, imported>>
Compact ==
    /\ wa.at = LastSeq /\ durable = LastSeq /\ base' = wa
    /\ UNCHANGED <<history, outbox, stubs, durable, cut, wa, gen, row,
                    replica, reported, serving, regenerated, fence, imported>>
Truncate ==
    /\ cut' \in (cut+1)..base.at /\ \A n \in Nodes : reported[n] >= cut'
    /\ UNCHANGED <<history, outbox, stubs, durable, base, wa, gen, row,
                    replica, reported, serving, regenerated, fence, imported>>
RestartWa ==
    /\ Crash /\ gen = 1 /\ gen' = gen+1
    /\ history' = SubSeq(history,1,durable) /\ wa' = base
    /\ UNCHANGED <<outbox, stubs, durable, base, cut, row, replica,
                    reported, serving, regenerated, fence, imported>>

Fetch(n) ==
    /\ replica[n].at >= cut
    /\ \E last \in (replica[n].at+1)..durable :
          replica' = [replica EXCEPT ![n] = Apply(@,last,n \notin serving)]
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, wa, gen, row,
                    reported, serving, regenerated, fence, imported>>
\* One storage is explicit. A stale sibling row in this pass rejects the entire POST.
Ack(n) ==
    /\ \E siblingRegresses \in BOOLEAN :
        reported' = IF siblingRegresses \/ replica[n].at < reported[n] THEN reported
                    ELSE [reported EXCEPT ![n] = replica[n].at]
    /\ serving' = IF replica[n].at = LastSeq THEN serving \cup {n} ELSE serving
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, wa, gen, row,
                    replica, regenerated, fence, imported>>
Restart(n,regen) ==
    /\ replica' = [replica EXCEPT ![n] = IF regen /\ ~InstallBase
                                         THEN [base EXCEPT !.data = Pristine] ELSE base]
    /\ serving' = serving \ {n}
    /\ regenerated' = IF regen THEN regenerated \cup {n} ELSE regenerated \ {n}
    /\ reported' = [reported EXCEPT ![n] = 0]
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, wa, gen, row,
                    fence, imported>>

Request ==
    /\ fence = -1 /\ LastSeq = Limit /\ durable = LastSeq /\ 1 \in serving /\ fence' = durable
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, wa, gen, row,
                    replica, reported, serving, regenerated, imported>>
Import(timeout) ==
    /\ fence >= 0 /\ imported.at = -1 /\ 1 \in serving
    /\ (timeout \/ replica[1].at >= fence)
    /\ imported' = [at |-> replica[1].at, timeout |-> timeout]
    /\ UNCHANGED <<history, outbox, stubs, durable, base, cut, wa, gen, row,
                    replica, reported, serving, regenerated, fence>>
Next ==
    \/ \E n \in Nodes : (\E i \in {n,5} : Publish(n,i)) \/ Fetch(n) \/ Ack(n)
                         \/ Restart(n,FALSE) \/ (n=1 /\ Restart(n,TRUE))
    \/ \E i \in 1..5 : Accept(i)
    \/ Persist \/ UnloadWa \/ AppearWa \/ ApplyWa \/ Report \/ Compact \/ Truncate \/ RestartWa
    \/ Request \/ Import(FALSE) \/ Import(TRUE)
Spec == Init /\ [][Next]_vars

Converges == /\ wa.at = LastSeq => wa.data = Truth
             /\ \A n \in Nodes \ regenerated : replica[n].at = LastSeq => replica[n].data = Truth
RegeneratedConverges == \A n \in regenerated : replica[n].at = LastSeq => replica[n].data = Truth
StubSafe == Replay(base.data,base.at+1,LastSeq,stubs) = Truth
NoLostCut == Replay(Pristine,1,LastSeq,{i \in 1..LastSeq : history[i]=5}) = Truth
CutSafe == cut <= base.at /\ \A n \in Nodes : replica[n].at >= cut
RowMonotonic == [][row'.generation > row.generation \/
                     (row'.generation = row.generation /\ row'.basis >= row.basis /\ row'.tail >= row.tail)]_vars
ImportFenced == imported.at = -1 \/ imported.timeout \/ imported.at >= fence
=============================================================================
