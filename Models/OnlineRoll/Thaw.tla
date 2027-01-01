------------------------------ MODULE Thaw ---------------------------------
EXTENDS Naturals
CONSTANT CheckDrain
VARIABLES pending, rejected, late, result
vars == <<pending, rejected, late, result>>
Init == /\ pending = 3 /\ rejected = 0 /\ late = FALSE /\ result = "busy"
Drain ==
    /\ pending > 0
    /\ pending' = pending - 1
    /\ rejected' \in {rejected, rejected + 1}
    /\ late' \in {late, TRUE}
    /\ UNCHANGED result
Finish ==
    /\ pending = 0
    /\ result' = IF CheckDrain /\ (late \/ rejected > 0) THEN "failed" ELSE "succeeded"
    /\ UNCHANGED <<pending, rejected, late>>
Spec == Init /\ [][Drain \/ Finish]_vars
Complete == result = "succeeded" => (pending = 0 /\ rejected = 0 /\ ~late)
=============================================================================
