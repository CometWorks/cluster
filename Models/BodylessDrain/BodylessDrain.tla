--------------------------- MODULE BodylessDrain ---------------------------
EXTENDS TLC

CONSTANT Adopt
VARIABLES phase, body, player
vars == <<phase, body, player>>

Init == /\ phase \in {"countdown", "retiring"}
        /\ body = "none"
        /\ player = "source"

\* The local player may have respawned before its dead row was updated.
RespawnAtSource == /\ phase = "retiring"
                   /\ body' = "source"
                   /\ phase' = "live"
                   /\ UNCHANGED player

FinishDeath == /\ phase = "countdown"
               /\ phase' = "retiring"
               /\ UNCHANGED <<body, player>>

Detach == /\ phase = "retiring" /\ body = "none"
          /\ phase' = "detached"
          /\ player' = "none"
          /\ UNCHANGED body

Switch == /\ phase = "detached"
          /\ phase' = "routed"
          /\ UNCHANGED <<body, player>>

AdoptReady == /\ phase = "routed"
              /\ player' = IF Adopt THEN "target" ELSE "none"
              /\ phase' = "closed"
              /\ UNCHANGED body

Respawn == /\ phase = "closed" /\ player = "target"
           /\ body' = "target"
           /\ phase' = "live"
           /\ UNCHANGED player

Drain == FinishDeath \/ Detach \/ Switch \/ AdoptReady
Next == Drain \/ RespawnAtSource \/ Respawn
FairSpec == Init /\ [][Next]_vars /\ WF_vars(Drain)

TypeOK == /\ phase \in {"countdown", "retiring", "detached", "routed", "closed", "live"}
          /\ body \in {"none", "source", "target"}
          /\ player \in {"none", "source", "target"}
OwnPlayer == body # "none" => player = body
CanRespawn == <>(phase = "live" \/ (phase = "closed" /\ player = "target"))
=============================================================================
