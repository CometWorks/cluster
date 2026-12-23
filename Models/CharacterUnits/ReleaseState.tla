---------------------------- MODULE ReleaseState ----------------------------
(* SE-2940, SE-2966: a standing body between the carrier's T and            *)
(* character-release, and its copy on the source until the drop. Its player *)
(* still controls it on the source. Items move between the body, a          *)
(* container that stays on the source and the carrier's container, whose    *)
(* source copy is a ghost by now (the target's copy counts). A lethal hit   *)
(* can come at any time; a death puts the body's items into a backpack.     *)
EXTENDS Naturals
CONSTANTS LiveState,   \* TRUE: the release hands over the live body, only its pose is from T
          GuardGhost,  \* TRUE: a player's transfer from or to a ghost's inventory is refused
          DeferDeath,  \* TRUE: a lethal hit on a sent body doesn't kill it on the source
          CarryDeath   \* TRUE: the release tells the target about that hit
VARIABLES phase, body, snapshot, other, ghost, carrier, bag, hit, dead, arrived
vars == <<phase, body, snapshot, other, ghost, carrier, bag, hit, dead, arrived>>
Total == 3

Init == /\ phase = "aboard" /\ body = 1 /\ other = 1 /\ ghost = 1
        /\ snapshot = 0 /\ carrier = 0 /\ bag = 0 /\ arrived = 0
        /\ hit = FALSE /\ dead = FALSE

Stop == /\ phase = "aboard" /\ phase' = "sent"
        /\ snapshot' = body /\ carrier' = ghost
        /\ UNCHANGED <<body, other, ghost, bag, hit, dead, arrived>>

Move == /\ phase \in {"aboard", "sent"} /\ ~dead
        /\ \/ /\ body > 0 /\ body' = body - 1 /\ other' = other + 1 /\ ghost' = ghost
           \/ /\ other > 0 /\ body' = body + 1 /\ other' = other - 1 /\ ghost' = ghost
           \/ /\ phase = "aboard" \/ ~GuardGhost
              /\ \/ /\ body > 0 /\ body' = body - 1 /\ ghost' = ghost + 1
                 \/ /\ ghost > 0 /\ body' = body + 1 /\ ghost' = ghost - 1
              /\ other' = other
        /\ UNCHANGED <<phase, snapshot, carrier, bag, hit, dead, arrived>>

\* A hit after the release is lost with the copy: DeferDeath refuses it.
Hit == /\ phase \in {"sent", "arrived"} /\ ~dead
       /\ hit' = (hit \/ phase = "sent")
       /\ IF DeferDeath
          THEN UNCHANGED <<body, bag, dead>>
          ELSE dead' = TRUE /\ bag' = bag + body /\ body' = 0
       /\ UNCHANGED <<phase, snapshot, other, ghost, carrier, arrived>>

\* The source's copy keeps its items until the drop.
Release == /\ phase = "sent" /\ phase' = "arrived"
           /\ arrived' = IF LiveState THEN body ELSE snapshot
           /\ dead' = (DeferDeath /\ CarryDeath /\ hit)
           /\ UNCHANGED <<body, snapshot, other, ghost, carrier, bag, hit>>

\* The target never started: the source simulates the carrier and the body again.
Resume == /\ phase = "sent" /\ phase' = "kept"
          /\ dead' = (dead \/ hit)
          /\ bag' = IF dead' /\ ~dead THEN bag + body ELSE bag
          /\ body' = IF dead' THEN 0 ELSE body
          /\ UNCHANGED <<snapshot, other, ghost, carrier, hit, arrived>>

Next == Stop \/ Move \/ Hit \/ Release \/ Resume
Spec == Init /\ [][Next]_vars

\* The source's ghost holds nothing of its own once the target started: the target has the carrier's container.
ItemsConserved == /\ phase = "arrived" => arrived + other + carrier + bag = Total
                  /\ phase = "kept" => body + other + ghost + bag = Total
DeadStaysDead == phase \in {"arrived", "kept"} /\ hit => dead
=============================================================================
