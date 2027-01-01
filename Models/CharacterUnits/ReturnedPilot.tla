--------------------------- MODULE ReturnedPilot ---------------------------
CONSTANTS
    CheckRole,   \* TRUE: the drop leaves a pilot alone whose unit this node simulates again
    CheckSeat,   \* TRUE: and one who sits in any unit this node simulates
    AtReturn,    \* TRUE: the entry goes in the frame in which the seat is simulated here again
    IgnoreLate   \* TRUE: a pilot who came back does not die of a hit that the old copy took after its release
VARIABLES
    unit,    \* where the pilot's seat is simulated: "source" or "target"
    whole,   \* the seat is still in the unit it left with; FALSE: the unit broke apart on the target
    old,     \* the copy the source kept at T is still there
    pilot,   \* the living pilot, wherever the seat is
    seated,  \* he sits in it; FALSE: he left it, or it was destroyed, after it came back
    sent,    \* the source's Sent entry
    late,    \* the old copy took a lethal hit after its release
    follow   \* the Gateway's follow of the first departure still runs
vars == <<unit, whole, old, pilot, seated, sent, late, follow>>

\* Right after T: the final state took the pilot to the target.
Init == /\ unit = "target" /\ whole = TRUE /\ old = TRUE /\ pilot = TRUE
        /\ seated = TRUE /\ sent = TRUE /\ late = FALSE /\ follow = TRUE

\* The ship breaks apart on the target: the seat is in a unit with another number.
Break == /\ unit = "target" /\ whole /\ whole' = FALSE
         /\ UNCHANGED <<unit, old, pilot, seated, sent, late, follow>>

\* DefersDeath: the source keeps the hit with the entry.
LateHit == /\ unit = "target" /\ old /\ sent /\ late' = TRUE
           /\ UNCHANGED <<unit, whole, old, pilot, seated, sent, follow>>

\* Stays: a pilot whose entry goes while he is here gets the hit that came with it.
Killed == late /\ ~IgnoreLate

\* The seat's unit is granted back. The seat takes the old copy as its pilot, or builds the pilot from the final state.
\* ForgetReturned runs every frame: with it the entry goes before anything can happen to the seat.
Return == /\ unit = "target" /\ unit' = "source" /\ old' = FALSE
          /\ sent' = (sent /\ ~AtReturn)
          /\ pilot' = (pilot /\ ~(sent /\ AtReturn /\ Killed))
          /\ UNCHANGED <<whole, seated, late, follow>>

\* The pilot stands up, or the cockpit is destroyed and throws him out.
Leave == /\ unit = "source" /\ seated /\ seated' = FALSE
         /\ UNCHANGED <<unit, whole, old, pilot, sent, late, follow>>

\* KeepOrForget, once a second. It knows the unit of T only.
Forget == /\ sent /\ unit = "source" /\ whole /\ sent' = FALSE
          /\ pilot' = (pilot /\ ~Killed)
          /\ UNCHANGED <<unit, whole, old, seated, late, follow>>

\* character-drop at the end of the follow, switched or not.
Drop == /\ follow /\ follow' = FALSE /\ sent' = FALSE
        /\ LET back == unit = "source" /\ ((CheckSeat /\ seated) \/ (CheckRole /\ whole))
               closes == sent /\ ~back
           IN /\ old' = (old /\ ~closes)
              /\ pilot' = (pilot /\ ~(closes /\ unit = "source") /\ ~(sent /\ back /\ Killed))
        /\ UNCHANGED <<unit, whole, seated, late>>

Next == Break \/ LateHit \/ Return \/ Leave \/ Forget \/ Drop
Spec == Init /\ [][Next]_vars /\ WF_vars(Drop)

PilotLives == pilot
\* The source keeps no copy of its own beside the living one once the follow is over.
OldCopyGoes == <>[](~old)
=============================================================================
