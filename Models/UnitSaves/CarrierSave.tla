---------------------------- MODULE CarrierSave ----------------------------
EXTENDS TLC
CONSTANT Early, Retry
VARIABLES body, saved, writing, due
vars == <<body, saved, writing, due>>
Positions == {"away", "standing", "seated"}

\* Between two ordinary deadlines. An older periodic write can still be in flight.
Init == /\ body \in Positions /\ saved = body /\ writing \in {body, "none"}
        /\ due = FALSE

Sample == /\ body' \in Positions \ {body}
          /\ due' = Early
          /\ UNCHANGED <<writing, saved>>

Capture == /\ due /\ writing = "none"
           /\ writing' = body /\ due' = FALSE
           /\ UNCHANGED <<body, saved>>

Commit == /\ writing # "none"
          /\ saved' = writing /\ writing' = "none"
          /\ UNCHANGED <<body, due>>

Fail == /\ writing # "none" /\ writing' = "none"
        /\ due' = (due \/ Retry)
        /\ UNCHANGED <<body, saved>>

Next == Sample \/ Capture \/ Commit \/ Fail
Spec == Init /\ [][Next]_vars
Covered == due \/ (IF writing = "none" THEN saved ELSE writing) = body
=============================================================================
