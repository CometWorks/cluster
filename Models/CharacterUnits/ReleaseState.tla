---------------------------- MODULE ReleaseState ----------------------------
(* SE-2940: a standing body between the carrier's T and character-release.  *)
(* Its player still controls it on the source. Items move between the body, *)
(* a container that stays on the source and the carrier's container, whose  *)
(* source copy is a ghost by now (the target's copy counts).                *)
EXTENDS Naturals
CONSTANTS LiveState,   \* TRUE: the release hands over the live body, only its pose is from T
          GuardGhost,  \* TRUE: a player's transfer from or to a ghost's inventory is refused
          RefuseDead   \* TRUE: the release refuses a body that died after T
VARIABLES phase, body, snapshot, other, ghost, carrier, dead, arrived
vars == <<phase, body, snapshot, other, ghost, carrier, dead, arrived>>
Total == 3

Init == /\ phase = "aboard" /\ body = 1 /\ other = 1 /\ ghost = 1
        /\ snapshot = 0 /\ carrier = 0 /\ dead = FALSE /\ arrived = 0

Stop == /\ phase = "aboard" /\ phase' = "sent"
        /\ snapshot' = body /\ carrier' = ghost
        /\ UNCHANGED <<body, other, ghost, dead, arrived>>

Move == /\ phase \in {"aboard", "sent"} /\ ~dead
        /\ \/ /\ body > 0 /\ body' = body - 1 /\ other' = other + 1 /\ ghost' = ghost
           \/ /\ other > 0 /\ body' = body + 1 /\ other' = other - 1 /\ ghost' = ghost
           \/ /\ phase = "aboard" \/ ~GuardGhost
              /\ \/ /\ body > 0 /\ body' = body - 1 /\ ghost' = ghost + 1
                 \/ /\ ghost > 0 /\ body' = body + 1 /\ ghost' = ghost - 1
              /\ other' = other
        /\ UNCHANGED <<phase, snapshot, carrier, dead, arrived>>

Die == /\ phase = "sent" /\ dead' = TRUE
       /\ UNCHANGED <<phase, body, snapshot, other, ghost, carrier, arrived>>

Release == /\ phase = "sent"
           /\ IF dead /\ RefuseDead
              THEN phase' = "refused" /\ UNCHANGED <<body, ghost, arrived>>
              ELSE /\ phase' = "arrived" /\ body' = 0 /\ ghost' = 0
                   /\ arrived' = IF LiveState THEN body ELSE snapshot
           /\ UNCHANGED <<snapshot, other, carrier, dead>>

Next == Stop \/ Move \/ Die \/ Release
Spec == Init /\ [][Next]_vars

\* The source's ghost holds nothing of its own: the target has the carrier's container.
ItemsConserved == /\ phase = "arrived" => arrived + other + carrier = Total
                  /\ phase = "refused" => body + other + carrier = Total
DeadStaysDead == ~(dead /\ phase = "arrived")
=============================================================================
