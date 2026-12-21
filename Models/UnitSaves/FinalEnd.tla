------------------------------ MODULE FinalEnd ------------------------------
EXTENDS TLC

CONSTANT AllowEnd
VARIABLES phase, grid, row, final
vars == <<phase, grid, row, final>>

Init == /\ phase = "active"
        /\ grid \in {"held", "resuming"}
        /\ row = TRUE /\ final = FALSE

Resume == /\ grid = "resuming" /\ grid' = "held"
          /\ UNCHANGED <<phase, row, final>>

Delete == /\ phase = "active" /\ grid = "held" /\ grid' = "deleted"
          /\ UNCHANGED <<phase, row, final>>

Close == /\ phase = "active" /\ phase' = "closed"
         /\ UNCHANGED <<grid, row, final>>

Capture == /\ phase = "closed" /\ grid = "held" /\ grid' = "captured"
           /\ final' = TRUE /\ UNCHANGED <<phase, row>>

End == /\ row /\ grid = "deleted" /\ (phase = "active" \/ AllowEnd)
       /\ row' = FALSE /\ UNCHANGED <<phase, grid, final>>

Empty == /\ phase = "closed" /\ (~row \/ final)
         /\ phase' = "empty" /\ UNCHANGED <<grid, row, final>>

Next == Resume \/ Delete \/ Close \/ Capture \/ End \/ Empty
Spec == Init /\ [][Next]_vars /\ WF_vars(Next)
StopCompletes == <>(phase = "empty")
NoResurrection == phase = "empty" => (row = (grid # "deleted"))
=============================================================================
