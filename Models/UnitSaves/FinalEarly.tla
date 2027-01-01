----------------------------- MODULE FinalEarly -----------------------------
(* SE-3243: a unit goes back to the node it came from during a clean stop. The node takes the unit's final state at the
   new epoch, 2, and its save may arrive while the row is still at epoch 1: the flip isn't committed, and the node
   counts as the owner before the last flip, whose save the Registry also takes. *)
EXTENDS Naturals

CONSTANT CheckEpoch    \* the save names the epoch it was taken at, and the Registry refuses one ahead of the row
VARIABLES row,         \* the row's epoch
          save,        \* the epoch of the stored final save, 0 none
          done, empty
vars == <<row, save, done, empty>>

Init == row = 1 /\ save = 0 /\ done = FALSE /\ empty = FALSE

Commit == row = 1 /\ row' = 2 /\ UNCHANGED <<save, done, empty>>

\* A save that is kept is never sent again; a refused one is, a second later.
Send == /\ ~done
        /\ IF CheckEpoch /\ row < 2 THEN UNCHANGED <<save, done>>
           ELSE save' = row /\ done' = TRUE
        /\ UNCHANGED <<row, empty>>

\* UnitsHoldingEmpty: the node owns the unit and has its save at the row's epoch.
Empty == done /\ row = 2 /\ save = row /\ empty' = TRUE /\ UNCHANGED <<row, save, done>>

Next == Commit \/ Send \/ Empty
Spec == Init /\ [][Next]_vars /\ WF_vars(Commit) /\ WF_vars(Send) /\ WF_vars(Empty)
\* The save in the store has the epoch of the state it was taken at.
SavedAtItsEpoch == save # 0 => save = 2
StopCompletes == <>empty
=============================================================================
