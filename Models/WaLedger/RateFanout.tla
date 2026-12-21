--------------------------- MODULE RateFanout ---------------------------
EXTENDS Naturals, Sequences
CONSTANTS PackLocal, OmitObserved
VARIABLES sent, depth
vars == <<sent, depth>>

\* Fragment counts from the sampled snapshots, including the node header.
Rates == IF OmitObserved THEN (IF PackLocal THEN 51 ELSE 578)
         ELSE (IF PackLocal THEN 362 ELSE 7888)
Gps == IF PackLocal THEN 216 ELSE 4682
Frames == <<Gps, Rates>>

Init == /\ sent = 0 /\ depth = 0
Send ==
    /\ sent < Len(Frames)
    /\ sent' = sent + 1
    /\ depth' = depth + Frames[sent']
Drain ==
    /\ depth > 0 /\ depth' = 0 /\ UNCHANGED sent
Next == Send \/ Drain
Spec == Init /\ [][Next]_vars
Fits == depth <= 8192
=============================================================================
