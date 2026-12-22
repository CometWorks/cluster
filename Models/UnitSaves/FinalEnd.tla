------------------------------ MODULE FinalEnd ------------------------------
(* The end of one unit in a clean stop. The unit has two grids, its root and another one. Blocks may split off the
   root as a new grid, which is in no unit until a unit pass gives it one. The regular unit pass, which does that and
   also gives a survivor of the root a unit of its own, stops with the node's close. *)
EXTENDS TLC

CONSTANTS AllowEnd,       \* a Closed owner may end a unit without grids
          SaveSurvivors,  \* the final pass saves the other grid also when the root is gone
          PlaceNew        \* the final pass gives a new grid its unit before it takes a final state
VARIABLES phase, held, live, row, saved, final,
          part,           \* the blocks that may split off: "root" (part of it), "new" (a grid in no unit), "unit"
          partSaved       \* the unit's newest save has those blocks
vars == <<phase, held, live, row, saved, final, part, partSaved>>

Grids == {"root", "other"}

Init == /\ phase = "active"
        /\ held \in {"held", "resuming"}
        /\ live = Grids /\ saved = Grids       \* the last periodic save has both
        /\ row = TRUE /\ final = FALSE
        /\ part = "root" /\ partSaved = TRUE

Resume == /\ held = "resuming" /\ held' = "held"
          /\ UNCHANGED <<phase, live, row, saved, final, part, partSaved>>

Delete(g) == /\ phase # "empty" /\ held = "held" /\ g \in live /\ live' = live \ {g}
             /\ UNCHANGED <<phase, held, row, saved, final, part, partSaved>>

Split == /\ phase # "empty" /\ held = "held" /\ "root" \in live /\ part = "root" /\ part' = "new"
         /\ UNCHANGED <<phase, held, live, row, saved, final, partSaved>>

\* The Registry writes the new unit's row and its save together.
Place == /\ part = "new" /\ (phase = "active" \/ (PlaceNew /\ phase = "closed")) /\ part' = "unit"
         /\ UNCHANGED <<phase, held, live, row, saved, final, partSaved>>

Close == /\ phase = "active" /\ phase' = "closed"
         /\ UNCHANGED <<held, live, row, saved, final, part, partSaved>>

Capture == /\ phase = "closed" /\ held = "held" /\ live # {}
           /\ "root" \in live \/ SaveSurvivors
           /\ PlaceNew => part # "new"
           /\ held' = "captured" /\ saved' = live /\ final' = TRUE
           /\ partSaved' = (part = "root" /\ "root" \in live)
           /\ UNCHANGED <<phase, live, row, part>>

End == /\ row /\ held = "held" /\ live = {} /\ (phase = "active" \/ AllowEnd)
       /\ row' = FALSE /\ UNCHANGED <<phase, held, live, saved, final, part, partSaved>>

Empty == /\ phase = "closed" /\ (~row \/ final)
         /\ PlaceNew => part # "new"
         /\ phase' = "empty" /\ UNCHANGED <<held, live, row, saved, final, part, partSaved>>

Step == Resume \/ Place \/ Close \/ Capture \/ End \/ Empty
Next == Step \/ Split \/ \E g \in Grids : Delete(g)
Spec == Init /\ [][Next]_vars /\ WF_vars(Step)
StopCompletes == <>(phase = "empty")
\* What the next start loads is what was alive at the stop: no deleted grid is back, no survivor is lost.
NoResurrection == phase = "empty" => (IF row THEN saved = live ELSE live = {})
\* Blocks that split off are loaded once: with their own unit, not lost and not in the old unit's save too.
SplitKept == phase = "empty" /\ part # "root" => part = "unit" /\ (row => ~partSaved)
=============================================================================
