------------------------------ MODULE SentAway ------------------------------
\* SE-3364: one unit and its player, who stays on node A. Load moves the unit from A to B. Then the player comes nearer.
EXTENDS Naturals
CONSTANTS Changes,    \* how often the world changes
          NoStay,     \* defect: a nearer player gets the unit at once, as before SE-3364
          NoReach,    \* defect: the unit stays away from a player who can touch it too
          NoEnd       \* defect: it stays for as long as A is over its budget
VARIABLES at,         \* the unit's node
          gap,        \* the player's distance: "far" beyond the near range, "near" within it, "reach" at the unit
          over,       \* A is slow, or over its budget with the unit
          sent,       \* the unit's last move was for load
          recent,     \* it came to its node within unit.loadMoveQuietSeconds
          changes
vars == <<at, gap, over, sent, recent, changes>>

Init == at = "A" /\ gap = "far" /\ over = FALSE /\ sent = FALSE /\ recent = FALSE /\ changes = 0

World == /\ changes < Changes /\ changes' = changes + 1 /\ UNCHANGED <<at, sent, recent>>
         /\ \/ \E g \in {"far", "near", "reach"} : gap' = g /\ UNCHANGED over
            \/ over' = ~over /\ UNCHANGED gap
\* The spread. The plan for kept units moves one the same way.
Spread == /\ at = "A" /\ gap = "far" /\ over /\ ~recent
          /\ at' = "B" /\ sent' = TRUE /\ recent' = TRUE /\ UNCHANGED <<gap, over, changes>>
Stays == /\ ~NoStay /\ sent /\ over
         /\ recent \/ NoEnd
         /\ gap = "near" \/ NoReach
\* The nearest player's rule.
Pull == /\ at = "B" /\ gap # "far" /\ ~Stays
        /\ at' = "A" /\ sent' = FALSE /\ recent' = TRUE /\ UNCHANGED <<gap, over, changes>>
Calm == recent /\ recent' = FALSE /\ UNCHANGED <<at, gap, over, sent, changes>>

Next == World \/ Spread \/ Pull \/ Calm
Spec == Init /\ [][Next]_vars /\ WF_vars(Spread) /\ WF_vars(Pull) /\ WF_vars(Calm)

\* A unit moved for load doesn't come straight back to a node that still has too much, unless the player can touch it.
NoReturn == [][at = "B" /\ at' = "A" /\ sent /\ recent /\ over => gap = "reach"]_vars
\* What the player can touch runs on the player's node: at once, whatever the load (ENABLED: nothing else has to happen).
Touch == at = "B" /\ gap = "reach" => ENABLED Pull
\* A player who stays near gets the unit in the end.
NearGets == <>[](gap = "near") => <>[](at = "A")
Settles == <>[][UNCHANGED at]_vars
=============================================================================
