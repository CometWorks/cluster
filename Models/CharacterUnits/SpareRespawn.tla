--------------------------- MODULE SpareRespawn ---------------------------
EXTENDS Naturals
CONSTANTS Nodes,        \* the regular node slots; one of them is the hot spare
          MaxRotations, \* rotations: a timer minutes apart, no fairness
          AvoidSpare    \* TRUE (SE-2967): a dead player's join leaves the hot spare out while another node serves
VARIABLES spare, row, session, unit, summons, respawned, rotations
vars == <<spare, row, session, unit, summons, respawned, rotations>>
None == "none"
Offline == "offline"

\* One dead player, logged off, whose row names the serving node it died on, and the offline unit of the
\* medical room it will ask for.
Init == /\ spare \in Nodes /\ row \in Nodes \ {spare}
        /\ session = None /\ unit = Offline /\ summons = None
        /\ respawned = FALSE /\ rotations = 0

\* ManagedRotation: the spare is promoted, n drains into it and n's slot restarts as the new spare under the
\* same name. The receiver adopts a dead player's session (BodylessDrain) and reports it, and takes n's units.
\* The row of a player who is logged off keeps naming n.
Rotate(n) ==
    /\ rotations < MaxRotations /\ n # spare
    /\ rotations' = rotations + 1
    /\ spare' = n
    /\ session' = IF session = n THEN spare ELSE session
    /\ row' = IF session = n THEN spare ELSE row
    /\ unit' = IF unit = n THEN spare ELSE unit
    /\ UNCHANGED <<summons, respawned>>

\* ResolveCharacterRoute, a dead row: the row's node (no epoch: a recycled slot counts as the same node).
\* AvoidSpare: not the hot spare while another node serves; the default backend picks among the serving nodes
\* (UnroutedBackend). The node the player joins reports it, dead.
Routes == IF AvoidSpare /\ row = spare /\ Nodes # {spare} THEN Nodes \ {spare} ELSE {row}
Join == /\ session = None /\ ~respawned
        /\ session' \in Routes
        /\ row' = session'
        /\ UNCHANGED <<spare, unit, summons, respawned, rotations>>

Logoff == /\ session # None /\ ~respawned
          /\ session' = None
          /\ UNCHANGED <<spare, row, unit, summons, respawned, rotations>>

\* UnitRespawns.Summon -> SummonUnit: the pending respawn asks again every 5 s. A hot spare is refused.
Summon == /\ session # None /\ ~respawned /\ unit # session
          /\ session # spare /\ summons # session
          /\ summons' = session
          /\ UNCHANGED <<spare, row, session, unit, respawned, rotations>>

\* PlaceUnits, PinOf, DecidePinned: the unit pass runs over the serving nodes (ServedNodes leaves the spare
\* out), so a summons to the spare counts as none. The load, or the grant and its flip, is one step here.
Place == /\ summons # None /\ summons # spare /\ unit # summons
         /\ unit' = summons
         /\ UNCHANGED <<spare, row, session, summons, respawned, rotations>>

\* RespawnRegistryService.CompleteUnitRespawn: the player's node simulates the unit.
Respawn == /\ session # None /\ unit = session /\ ~respawned
           /\ respawned' = TRUE
           /\ UNCHANGED <<spare, row, session, unit, summons, rotations>>

Next == (\E n \in Nodes : Rotate(n)) \/ Join \/ Logoff \/ Summon \/ Place \/ Respawn

\* The node's retry and the Gateway's unit pass keep running. Joining and leaving are the player's.
Spec == Init /\ [][Next]_vars /\ WF_vars(Summon) /\ WF_vars(Place) /\ WF_vars(Respawn)

TypeOK == /\ spare \in Nodes /\ row \in Nodes
          /\ session \in Nodes \cup {None}
          /\ unit \in Nodes \cup {Offline}
          /\ summons \in Nodes \cup {None}

\* A dead player is never on the hot spare.
NotOnSpare == session # spare

\* A dead player who stays connected respawns at the medical room it asked for.
Respawns == (session # None) ~> (respawned \/ session = None)
=============================================================================
