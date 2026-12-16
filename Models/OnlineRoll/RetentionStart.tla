--------------------------- MODULE RetentionStart --------------------------
EXTENDS Naturals
CONSTANT Guard
VARIABLES ready, swapping, first, bad
vars == <<ready, swapping, first, bad>>
Init == /\ ready = FALSE /\ swapping = FALSE /\ first = TRUE /\ bad = FALSE
Change ==
    /\ ready' \in BOOLEAN /\ swapping' \in BOOLEAN /\ UNCHANGED <<first, bad>>
Collect ==
    /\ ~Guard \/ (~swapping /\ (~first \/ ready))
    /\ bad' = (swapping \/ (first /\ ~ready))
    /\ first' = FALSE
    /\ UNCHANGED <<ready, swapping>>
Spec == Init /\ [][Change \/ Collect]_vars
Admitted == ~bad
=============================================================================
