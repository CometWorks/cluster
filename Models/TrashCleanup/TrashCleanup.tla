--------------------------- MODULE TrashCleanup ---------------------------
CONSTANTS Guard, UnitGrace
VARIABLES phase, marked, closed
vars == <<phase, marked, closed>>

\* "loose" is a multi-block head after detach grace, when the player leaves.
\* "start" is a unit's grids just added on a node by a flip, load or resume,
\* before their links form again.
Init == /\ phase \in {"live", "loose", "start"} /\ marked = FALSE /\ closed = FALSE
Advance == /\ \/ /\ phase = "live" /\ phase' = "frozen"
              \/ /\ phase = "frozen" /\ phase' = "grace"
              \/ /\ phase \in {"grace", "reconnect", "start"}
                 /\ phase' \in {"linked", "debris"}
           /\ UNCHANGED <<marked, closed>>
InGrace == phase = "grace" \/ (UnitGrace /\ phase = "start")
Protected == phase \in {"frozen", "reconnect"} \/ InGrace
Allowed == phase # "linked" /\ ~(Guard /\ Protected)
Sweep == /\ ~marked /\ ~InGrace /\ Allowed
         /\ marked' = TRUE /\ UNCHANGED <<phase, closed>>
\* A direct removal and a countdown both go through RemoveGrid.
Remove == /\ marked' = FALSE
          /\ IF Guard /\ phase = "loose"
                THEN /\ phase' = "reconnect" /\ closed' = FALSE
                ELSE /\ UNCHANGED phase /\ closed' = Allowed
Next == ~closed /\ (Advance \/ Sweep \/ Remove)
Spec == Init /\ [][Next]_vars
Safe == (Protected \/ phase \in {"linked", "start"}) => ~closed
Reconnect == phase = "loose" => ~closed
DebrisEligible == phase = "debris" /\ ~closed => ENABLED (Remove /\ closed')
=============================================================================
