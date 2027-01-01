------------------------------ MODULE Serving -----------------------------
EXTENDS Naturals
CONSTANT Guard
VARIABLES phase, parked, accepted
vars == <<phase, parked, accepted>>
Init == /\ phase = "loading" /\ parked = FALSE /\ accepted = FALSE
Next ==
    \/ /\ phase' = "serving" /\ UNCHANGED <<parked, accepted>>
    \/ /\ parked' = TRUE /\ UNCHANGED <<phase, accepted>>
    \/ /\ parked /\ (~Guard \/ phase = "serving")
       /\ accepted' = TRUE /\ UNCHANGED <<phase, parked>>
Spec == Init /\ [][Next]_vars
Ready == accepted => phase = "serving"
=============================================================================
