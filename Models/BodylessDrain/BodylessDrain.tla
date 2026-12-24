--------------------------- MODULE BodylessDrain ---------------------------
EXTENDS TLC

CONSTANTS Adopt,
          HoldClose  \* TRUE: the source closes only once it let the player go. The switch runs off the
                     \* unit control thread, so nothing else orders the two.
VARIABLES phase, body, player, source
vars == <<phase, body, player, source>>

Init == /\ phase \in {"countdown", "retiring"}
        /\ body = "none"
        /\ player = "source"
        /\ source = "open"

\* The local player may have respawned before its dead row was updated.
RespawnAtSource == /\ phase = "retiring" /\ source = "open"
                   /\ body' = "source"
                   /\ phase' = "live"
                   /\ UNCHANGED <<player, source>>

FinishDeath == /\ phase = "countdown" /\ source = "open"
               /\ phase' = "retiring"
               /\ UNCHANGED <<body, player, source>>

Detach == /\ phase = "retiring" /\ body = "none" /\ source = "open"
          /\ phase' = "detached"
          /\ player' = "none"
          /\ UNCHANGED <<body, source>>

Switch == /\ phase = "detached"
          /\ phase' = "routed"
          /\ UNCHANGED <<body, player, source>>

AdoptReady == /\ phase = "routed"
              /\ player' = IF Adopt THEN "target" ELSE "none"
              /\ phase' = "adopted"
              /\ UNCHANGED <<body, source>>

Respawn == /\ phase = "adopted" /\ player = "target"
           /\ body' = "target"
           /\ phase' = "live"
           /\ UNCHANGED <<player, source>>

\* The dead player selects a unit on another node (SE-3098). The next move starts after the last one has ended, so the
\* target is the new source, with the player on it.
ChooseAgain == /\ phase = "adopted" /\ player = "target"
               /\ phase' = "retiring"
               /\ player' = "source"
               /\ source' = "open"
               /\ UNCHANGED body

\* The process ends soon after: no call to it is answered.
CloseSource == /\ source = "open" /\ body # "source"
               /\ HoldClose => phase \in {"routed", "adopted", "live"}
               /\ source' = "closed"
               /\ UNCHANGED <<phase, body, player>>

Drain == FinishDeath \/ Detach \/ Switch \/ AdoptReady
Next == Drain \/ RespawnAtSource \/ Respawn \/ ChooseAgain \/ CloseSource
FairSpec == Init /\ [][Next]_vars /\ WF_vars(Drain)

TypeOK == /\ phase \in {"countdown", "retiring", "detached", "routed", "adopted", "live"}
          /\ body \in {"none", "source", "target"}
          /\ player \in {"none", "source", "target"}
          /\ source \in {"open", "closed"}
OwnPlayer == body # "none" => player = body
CanRespawn == []<>(phase = "live" \/ (phase = "adopted" /\ player = "target"))
=============================================================================
