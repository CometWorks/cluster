------------------------------ MODULE ParkEmpty ------------------------------
(***************************************************************************)
(* A node closed while it parks a unit (SE-2944). The unload takes the     *)
(* unit out of the simulated set at once, but its grids run on until the   *)
(* park captures them: that waits for the accounting clock, and the save   *)
(* takes a round trip. The final pass covers simulated units only.         *)
(***************************************************************************)
EXTENDS Naturals

CONSTANTS
    MaxTicks,
    ParkHoldsEmpty \* TRUE: the node reports Empty only once its parked units are saved.
                   \* FALSE: it looks at simulated units only; the last periodic save passes for theirs.

VARIABLES
    state,   \* the version of the unit's state the node's grids hold
    saved,   \* the Registry's newest save of the unit, from this node at the row's epoch
    role,    \* "sim", "waiting" (parked, grids still there) or "captured" (parked, grids closed)
    phase    \* the node: "active", "closed" or "empty"
vars == << state, saved, role, phase >>

Init == state = 1 /\ saved = 1 /\ role = "sim" /\ phase = "active"

Tick == /\ role # "captured" /\ phase # "empty" /\ state < MaxTicks
        /\ state' = state + 1 /\ UNCHANGED << saved, role, phase >>

\* TickUnitSaves saves simulated units only.
Periodic == /\ role = "sim" /\ saved < state
            /\ saved' = state /\ UNCHANGED << state, role, phase >>

\* An unload is refused once the final pass started (LatePark in UnitSaves.tla).
Unload == /\ role = "sim" /\ phase = "active"
          /\ role' = "waiting" /\ UNCHANGED << state, saved, phase >>

Close == phase = "active" /\ phase' = "closed" /\ UNCHANGED << state, saved, role >>

\* The clock answered or failed (ParkUnit), or the final pass took a simulated unit.
Capture == /\ role = "waiting" \/ (role = "sim" /\ phase = "closed")
           /\ phase # "empty"
           /\ role' = "captured" /\ UNCHANGED << state, saved, phase >>

Save == /\ role = "captured" /\ phase # "empty" /\ saved < state
        /\ saved' = state /\ UNCHANGED << state, role, phase >>

\* FinalSavesWritten, then MarkEmpty, which finds a save of this node at the row's epoch.
Empty == /\ phase = "closed" /\ role # "sim"
         /\ ParkHoldsEmpty => (role = "captured" /\ saved = state)
         /\ phase' = "empty" /\ UNCHANGED << state, saved, role >>

Next == Tick \/ Periodic \/ Unload \/ Close \/ Capture \/ Save \/ Empty
Spec == Init /\ [][Next]_vars
        /\ WF_vars(Close) /\ WF_vars(Capture) /\ WF_vars(Save) /\ WF_vars(Empty)

\* The next owner resumes from the Registry's save: a drained node leaves nothing newer behind.
DrainLosesNothing == phase = "empty" => saved = state
DrainCompletes == <>(phase = "empty")
=============================================================================
