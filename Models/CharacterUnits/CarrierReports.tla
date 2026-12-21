--------------------------- MODULE CarrierReports ---------------------------
EXTENDS Naturals
CONSTANT RecheckOwner
VARIABLES owner, last, tick, duplicate
vars == <<owner, last, tick, duplicate>>

\* One seated body, two nodes, all reports within the duplicate window.
Init == /\ owner = 1 /\ last = [n \in 1..2 |-> 0]
        /\ tick = 0 /\ duplicate = FALSE

\* The unit moves before the source reports transit, or the transit report is lost.
Flip == /\ owner' = 3 - owner
        /\ UNCHANGED <<last, tick, duplicate>>

Transit == /\ last' = [last EXCEPT ![3 - owner] = 0]
           /\ UNCHANGED <<owner, tick, duplicate>>

Report ==
    LET OtherEvidence(n) == /\ last[n] > last[owner]
                            /\ (~RecheckOwner \/ n = owner)
    IN  /\ tick < 5
        /\ tick' = tick + 1
        /\ duplicate' = (last[owner] > 0 /\ OtherEvidence(3 - owner))
        /\ last' = [last EXCEPT ![owner] = tick']
        /\ UNCHANGED owner

Spec == Init /\ [][Flip \/ Report \/ Transit]_vars
NoFalseClose == ~duplicate
=============================================================================
