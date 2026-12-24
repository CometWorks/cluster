--------------------------- MODULE ReturnedPilot ---------------------------
CONSTANT CheckRole   \* TRUE: the drop leaves a pilot alone whose unit this node simulates again
VARIABLES
    unit,    \* where the unit is simulated: "source" or "target"
    old,     \* the copy the source kept at T is still there
    pilot,   \* the living pilot in the unit's seat, wherever the unit is
    sent,    \* the source's Sent entry
    follow   \* the Gateway's follow of the first departure still runs
vars == <<unit, old, pilot, sent, follow>>

\* Right after T: the final state took the pilot to the target.
Init == /\ unit = "target" /\ old = TRUE /\ pilot = TRUE /\ sent = TRUE /\ follow = TRUE

\* The unit is granted back. Its seat takes the old copy as its pilot, or builds the pilot from the final state.
Return == /\ unit = "target" /\ unit' = "source" /\ old' = FALSE
          /\ UNCHANGED <<pilot, sent, follow>>

\* KeepOrForget, once a second.
Forget == /\ sent /\ unit = "source" /\ sent' = FALSE
          /\ UNCHANGED <<unit, old, pilot, follow>>

\* character-drop at the end of the follow, switched or not.
Drop == /\ follow /\ follow' = FALSE /\ sent' = FALSE
        /\ LET closes == sent /\ ~(CheckRole /\ unit = "source")
           IN /\ old' = (old /\ ~closes)
              /\ pilot' = (pilot /\ ~(closes /\ unit = "source"))
        /\ UNCHANGED unit

Next == Return \/ Forget \/ Drop
Spec == Init /\ [][Next]_vars /\ WF_vars(Drop)

PilotLives == pilot
\* The source keeps no copy of its own beside the living one once the follow is over.
OldCopyGoes == <>[](~old)
=============================================================================
