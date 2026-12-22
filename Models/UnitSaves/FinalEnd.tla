------------------------------ MODULE FinalEnd ------------------------------
(* The end of one unit in a clean stop. The unit has two grids, its root and another one. The unit pass, which gives a
   survivor of the root a unit of its own, stopped with the node's close, so it is not here. *)
EXTENDS TLC

CONSTANTS AllowEnd,       \* a Closed owner may end a unit without grids
          SaveSurvivors   \* the final pass saves the other grid also when the root is gone
VARIABLES phase, held, live, row, saved, final
vars == <<phase, held, live, row, saved, final>>

Grids == {"root", "other"}

Init == /\ phase = "active"
        /\ held \in {"held", "resuming"}
        /\ live = Grids /\ saved = Grids       \* the last periodic save has both
        /\ row = TRUE /\ final = FALSE

Resume == /\ held = "resuming" /\ held' = "held"
          /\ UNCHANGED <<phase, live, row, saved, final>>

Delete(g) == /\ phase # "empty" /\ held = "held" /\ g \in live /\ live' = live \ {g}
             /\ UNCHANGED <<phase, held, row, saved, final>>

Close == /\ phase = "active" /\ phase' = "closed"
         /\ UNCHANGED <<held, live, row, saved, final>>

Capture == /\ phase = "closed" /\ held = "held" /\ live # {}
           /\ "root" \in live \/ SaveSurvivors
           /\ held' = "captured" /\ saved' = live /\ final' = TRUE
           /\ UNCHANGED <<phase, live, row>>

End == /\ row /\ held = "held" /\ live = {} /\ (phase = "active" \/ AllowEnd)
       /\ row' = FALSE /\ UNCHANGED <<phase, held, live, saved, final>>

Empty == /\ phase = "closed" /\ (~row \/ final)
         /\ phase' = "empty" /\ UNCHANGED <<held, live, row, saved, final>>

Step == Resume \/ Close \/ Capture \/ End \/ Empty
Next == Step \/ \E g \in Grids : Delete(g)
Spec == Init /\ [][Next]_vars /\ WF_vars(Step)
StopCompletes == <>(phase = "empty")
\* What the next start loads is what was alive at the stop: no deleted grid is back, no survivor is lost.
NoResurrection == phase = "empty" => (IF row THEN saved = live ELSE live = {})
=============================================================================
