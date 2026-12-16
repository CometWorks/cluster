----------------------------- MODULE SwapTail ------------------------------
EXTENDS Naturals
CONSTANT Guard
VARIABLES phase, tail, base
vars == <<phase, tail, base>>
Init == /\ phase = "idle" /\ tail = 0 /\ base = 0
Edit ==
    /\ phase \in {"idle","rolling","settling"} /\ tail < 2
    /\ tail' = tail + 1 /\ UNCHANGED <<phase, base>>
Compact ==
    /\ phase # "closed"
    /\ base' = tail /\ UNCHANGED <<phase, tail>>
Advance ==
    /\ ~Guard \/ tail = base
    /\ \/ /\ phase = "idle" /\ phase' \in {"rolling", "settling"}
       \/ /\ phase = "rolling" /\ phase' = "settling"
       \/ /\ phase = "settling" /\ phase' = "closed"
    /\ UNCHANGED <<tail, base>>
Done == /\ phase = "closed" /\ UNCHANGED vars
Spec == Init /\ [][Edit \/ Compact \/ Advance \/ Done]_vars
Covered == phase = "closed" => tail = base
=============================================================================
