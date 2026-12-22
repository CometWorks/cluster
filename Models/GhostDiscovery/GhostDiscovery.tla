---------------------------- MODULE GhostDiscovery ----------------------------
\* One viewer, two possible sources and one grid. A late snapshot must never
\* replace a shadow, a local simulation or a different owner's view.
\* SE-3007: a shown ghost follows a new owner at once and keeps its entity (Keep).
\* What it shows still comes from the old owner until a snapshot of the new one
\* was compared with it (Recheck).
CONSTANTS CheckRole, CheckSource, Keep, Recheck
VARIABLES role, wanted, fetch, shown, content, checked
vars == <<role, wanted, fetch, shown, content, checked>>
Peers == {"eu", "us"}
None == "none"
Protected == {"shadow", "sim", "stopped"}
Roles == Protected \cup {"plain"}
Init == /\ role = "plain" /\ wanted = None /\ fetch = None /\ shown = None
        /\ content = None /\ checked = FALSE
Interest == /\ wanted' \in Peers \cup {None}
            /\ IF wanted' = wanted
               THEN UNCHANGED <<shown, content, checked>>
               ELSE IF Keep /\ shown # None /\ wanted' # None
                    THEN /\ shown' = wanted'
                         /\ checked' = (checked /\ ~Recheck)
                         /\ UNCHANGED content
                    ELSE shown' = None /\ content' = None /\ checked' = FALSE
            /\ UNCHANGED <<role, fetch>>
Flip == /\ role' \in Roles
        /\ shown' = None /\ content' = None /\ checked' = FALSE
        /\ UNCHANGED <<wanted, fetch>>
Start == /\ role = "plain" /\ wanted \in Peers /\ fetch = None
         /\ shown = None \/ ~checked
         /\ fetch' = wanted
         /\ UNCHANGED <<wanted, role, shown, content, checked>>
Admitted == (~CheckRole \/ role = "plain") /\ (~CheckSource \/ wanted = fetch)
Finish == /\ fetch # None
          /\ IF Admitted
             THEN shown' = fetch /\ content' = fetch /\ checked' = TRUE
             ELSE UNCHANGED <<shown, content, checked>>
          /\ fetch' = None
          /\ UNCHANGED <<wanted, role>>
Spec == Init /\ [][Interest \/ Flip \/ Start \/ Finish]_vars
LocalWins == role \in Protected => shown = None
CurrentSource == shown # None => shown = wanted
\* A ghost counted as compared shows the content of the node it follows.
Compared == checked => content = shown /\ shown = wanted
=============================================================================
