---------------------------- MODULE GhostDiscovery ----------------------------
\* One viewer, two possible sources and one grid. A late snapshot must never
\* replace a shadow, a local simulation or a different owner's view.
CONSTANTS CheckRole, CheckSource
VARIABLES role, wanted, fetch, shown
vars == <<role, wanted, fetch, shown>>
Peers == {"eu", "us"}
None == "none"
Protected == {"shadow", "sim", "stopped"}
Roles == Protected \cup {"plain"}
Init == /\ role = "plain" /\ wanted = None /\ fetch = None /\ shown = None
Interest == /\ wanted' \in Peers \cup {None}
            /\ shown' = IF wanted' = wanted THEN shown ELSE None
            /\ UNCHANGED <<role, fetch>>
Flip == /\ role' \in Roles
        /\ shown' = None
        /\ UNCHANGED <<wanted, fetch>>
Start == /\ role = "plain" /\ wanted \in Peers /\ fetch = None /\ shown = None
         /\ fetch' = wanted
         /\ UNCHANGED <<wanted, role, shown>>
Finish == /\ fetch # None
          /\ shown' = IF (~CheckRole \/ role = "plain") /\ (~CheckSource \/ wanted = fetch)
                      THEN fetch ELSE shown
          /\ fetch' = None
          /\ UNCHANGED <<wanted, role>>
Spec == Init /\ [][Interest \/ Flip \/ Start \/ Finish]_vars
LocalWins == role \in Protected => shown = None
CurrentSource == shown # None => shown = wanted
=============================================================================
