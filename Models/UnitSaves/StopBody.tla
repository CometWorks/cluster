------------------------------ MODULE StopBody ------------------------------
(* SE-2940: one body at a clean stop. Aboard a unit it is in the unit's     *)
(* final save, alone in the Registry's save. A join after the restart reads *)
(* the one the character row names.                                         *)
EXTENDS Naturals
CONSTANTS FinalControlled, \* TRUE: the final state holds a body its player still controls
          ClosedReports    \* TRUE: the Registry takes a Closed node's body reports, and Empty waits for them
VARIABLES node, place, version, row, alone, final
vars == <<node, place, version, row, alone, final>>
None == 9

Init == /\ node = "active" /\ place \in {"aboard", "alone"} /\ version = 0
        /\ row = place /\ alone = 0 /\ final = None
\* The player moves items, steps on or off, up to the final state (the node samples once a second).
Change == /\ node \in {"active", "closed"} /\ version < 2 /\ version' = version + 1
          /\ place' \in {"aboard", "alone"}
          /\ UNCHANGED <<node, row, alone, final>>
Report == /\ node = "active" \/ (ClosedReports /\ node \in {"closed", "final"})
          /\ row' = place /\ alone' = IF place = "alone" THEN version ELSE alone
          /\ UNCHANGED <<node, place, version, final>>
Close == /\ node = "active" /\ node' = "closed"
         /\ UNCHANGED <<place, version, row, alone, final>>
Final == /\ node = "closed" /\ node' = "final"
         /\ final' = IF place = "aboard" /\ FinalControlled THEN version ELSE None
         /\ UNCHANGED <<place, version, row, alone>>
Empty == /\ node = "final"
         /\ ClosedReports => row = place /\ (place = "alone" => alone = version)
         /\ node' = "empty"
         /\ UNCHANGED <<place, version, row, alone, final>>

Next == Change \/ Report \/ Close \/ Final \/ Empty
Spec == Init /\ [][Next]_vars
InOneSave == node = "empty" =>
    IF place = "aboard" THEN row = "aboard" /\ final = version
    ELSE row = "alone" /\ alone = version /\ final = None
=============================================================================
