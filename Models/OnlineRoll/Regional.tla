------------------------------ MODULE Regional ------------------------------
EXTENDS Naturals
CONSTANT LocalOnly
VARIABLES links, spare, pending, last
vars == <<links, spare, pending, last>>
Regions == {"eu", "us"}
Init == /\ links = Regions /\ spare = Regions /\ pending = Regions
        /\ last = "none"
Change == /\ links' \in SUBSET Regions /\ spare' \in SUBSET Regions
          /\ UNCHANGED <<pending, last>>
Drain(r, dest) ==
    /\ r \in pending /\ dest \in spare
    /\ LocalOnly => (r = dest /\ links = Regions)
    /\ pending' = pending \ {r}
    /\ last' = IF r = dest /\ links = Regions THEN "safe" ELSE "unsafe"
    /\ UNCHANGED <<links, spare>>
Next == Change \/ (\E r, dest \in Regions : Drain(r, dest))
Spec == Init /\ [][Next]_vars
LocalDrain == last # "unsafe"
=============================================================================
