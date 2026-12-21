--------------------------- MODULE FollowCleanup ---------------------------
EXTENDS Naturals
CONSTANTS DropOnFailure, SettleRoute, TargetReports
VARIABLES phase, sent, route
vars == <<phase, sent, route>>

\* One flip, after the source has marked its character sent. A pilot arrives
\* with the ship, a standing character through character-arrive.
Init == /\ phase = "sent" /\ sent = TRUE /\ route = "transit"
Arrive == /\ phase = "sent" /\ phase' = "arrived"
          /\ UNCHANGED <<sent, route>>
Resume == /\ phase = "sent" /\ phase' = "resumed" /\ sent' = FALSE
          /\ route' = "source"
Adopt == /\ phase = "arrived" /\ phase' \in {"switched", "refused"}
         /\ sent' = (phase' = "refused" /\ ~DropOnFailure)
         /\ route' = IF phase' = "refused" /\ SettleRoute THEN "target" ELSE route

\* Once the target has reported its body, an old sent marker on the source
\* can overwrite the route again at every heartbeat.
Heartbeat == /\ phase \in {"arrived", "switched", "refused"}
             /\ route' \in ((IF TargetReports THEN {"target"} ELSE {}) \cup
                             (IF sent THEN {"transit"} ELSE {}))
             /\ UNCHANGED <<phase, sent>>

Spec == Init /\ [][Arrive \/ Resume \/ Adopt \/ Heartbeat]_vars /\ WF_vars(Heartbeat)
RouteSettles == (phase = "refused") ~> [] (route = "target")
=============================================================================
