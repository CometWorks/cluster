---- MODULE WaZones ----
EXTENDS Naturals, FiniteSets, Sequences
\* Each distinct operation adds one zone. A repeated id must return a view
\* at least as new as its effect, even after recovery, without adding it twice.
CONSTANTS Ops, Budget, Compact
VARIABLES applied, saved, reply
vars == <<applied, saved, reply>>
Ids(a) == {a[i] : i \in DOMAIN a}
Bytes(a) == IF Compact THEN Len(a) ELSE Len(a) + (Len(a) * (Len(a)+1)) \div 2

Init == /\ applied = <<>> /\ saved = <<>> /\ reply = <<>>
Command(op) ==
    /\ applied' = IF op \in Ids(applied) THEN applied ELSE Append(applied, op)
    /\ UNCHANGED <<saved, reply>>
Save ==
    /\ Bytes(applied) <= Budget
    /\ saved' = applied
    /\ UNCHANGED <<applied, reply>>
Answer(op) ==
    /\ op \in Ids(saved)
    /\ reply' = <<op, applied>>
    /\ UNCHANGED <<applied, saved>>
Recover == /\ applied' = saved /\ UNCHANGED <<saved, reply>>
Next == Save \/ Recover \/ (\E op \in Ops : Command(op) \/ Answer(op))
Spec == Init /\ [][Next]_vars
Fits == Bytes(applied) <= Budget
Once == Len(applied) = Cardinality(Ids(applied))
Durable == reply = <<>> \/ (reply[1] \in Ids(saved) /\ reply[1] \in Ids(reply[2]))
====
