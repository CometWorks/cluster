--------------------------- MODULE SpareRecovery ---------------------------
EXTENDS Naturals
CONSTANT LocalOnly
VARIABLES ready, designated
vars == <<ready, designated>>
Hosts == {"eu", "us"}
Init == /\ ready = Hosts /\ designated = [h \in Hosts |-> 1]

\* During a roll the designated spare may be between incarnations.
Restart == /\ ready' \in SUBSET Hosts
           /\ UNCHANGED designated

\* A dead serving slot comes back as the spare on its own host.
Promote(dead, receiver) ==
    /\ receiver \in ready
    /\ receiver = dead \/ (~LocalOnly /\ dead \notin ready)
    /\ designated' = [designated EXCEPT ![receiver] = @ - 1, ![dead] = @ + 1]
    /\ ready' = ready \ {receiver}

Next == Restart \/ (\E dead, receiver \in Hosts : Promote(dead, receiver))
Spec == Init /\ [][Next]_vars
LocalCapacity == \A h \in Hosts : designated[h] = 1
=============================================================================
