---------------------------- MODULE GhostDiscovery ----------------------------
\* One viewer, two possible sources and one grid. A late snapshot must never
\* replace a shadow, a local simulation or a different owner's view.
\* A source that is only silent keeps its grid in the viewer's list, a dead one
\* doesn't.
CONSTANTS CheckRole, CheckSource, KeepSilent
VARIABLES role, wanted, fetch, shown, owner, near, node
vars == <<role, wanted, fetch, shown, owner, near, node>>
Peers == {"eu", "us"}
None == "none"
Protected == {"shadow", "sim", "stopped"}
Roles == Protected \cup {"plain"}
Listed(state) == state = "up" \/ (KeepSilent /\ state = "silent")
Init == /\ role = "plain" /\ wanted = None /\ fetch = None /\ shown = None
        /\ owner = "eu" /\ near = FALSE /\ node = [p \in Peers |-> "up"]
World == /\ owner' \in Peers /\ near' \in BOOLEAN
         /\ node' \in [Peers -> {"up", "silent", "dead"}]
         /\ wanted' = IF near' /\ Listed(node'[owner']) THEN owner' ELSE None
         /\ shown' = IF wanted' = wanted THEN shown ELSE None
         /\ UNCHANGED <<role, fetch>>
Flip == /\ role' \in Roles
        /\ shown' = None
        /\ UNCHANGED <<wanted, fetch, owner, near, node>>
Start == /\ role = "plain" /\ wanted \in Peers /\ fetch = None /\ shown = None
         /\ node[wanted] = "up"
         /\ fetch' = wanted
         /\ UNCHANGED <<wanted, role, shown, owner, near, node>>
Finish == /\ fetch # None
          /\ shown' = IF (~CheckRole \/ role = "plain") /\ (~CheckSource \/ wanted = fetch)
                      THEN fetch ELSE shown
          /\ fetch' = None
          /\ UNCHANGED <<wanted, role, owner, near, node>>
Spec == Init /\ [][World \/ Flip \/ Start \/ Finish]_vars
LocalWins == role \in Protected => shown = None
CurrentSource == shown # None => shown = wanted
SilentStays == near /\ node[owner] # "dead" => wanted = owner
=============================================================================
