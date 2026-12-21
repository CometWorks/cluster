--------------------------- MODULE TrashCleanup ---------------------------
CONSTANT Guard
VARIABLES phase, marked, closed
vars == <<phase, marked, closed>>

\* "loose" is a multi-block head after detach grace, when the player leaves.
Init == /\ phase \in {"live", "loose"} /\ marked = FALSE /\ closed = FALSE
Advance == /\ \/ /\ phase = "live" /\ phase' = "frozen"
              \/ /\ phase = "frozen" /\ phase' = "grace"
              \/ /\ phase \in {"grace", "reconnect"} /\ phase' \in {"linked", "debris"}
           /\ UNCHANGED <<marked, closed>>
Protected == phase \in {"frozen", "grace", "reconnect"}
Allowed == phase # "linked" /\ ~(Guard /\ Protected)
Sweep == /\ ~marked /\ phase # "grace" /\ Allowed
         /\ marked' = TRUE /\ UNCHANGED <<phase, closed>>
\* A direct removal and a countdown both go through RemoveGrid.
Remove == /\ marked' = FALSE
          /\ IF Guard /\ phase = "loose"
                THEN /\ phase' = "reconnect" /\ closed' = FALSE
                ELSE /\ UNCHANGED phase /\ closed' = Allowed
Next == ~closed /\ (Advance \/ Sweep \/ Remove)
Spec == Init /\ [][Next]_vars
Safe == (Protected \/ phase = "linked") => ~closed
Reconnect == phase = "loose" => ~closed
DebrisEligible == phase = "debris" /\ ~closed => ENABLED (Remove /\ closed')
=============================================================================
