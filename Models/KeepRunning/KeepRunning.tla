---------------------------- MODULE KeepRunning ----------------------------
\* SE-3262: the picked drones of one player that stay loaded with nobody near. Drone d is the player's d-th pick
\* and costs one unit of load.
EXTENDS Integers, FiniteSets
CONSTANTS Nodes, Picks, Low, High, Budget,
          StartMax,    \* a node takes a drone above Low up to this load (85% of the budget)
          Changes,     \* how often the world outside the plan changes
          PauseAny,    \* defect: a full node pauses the last pick, whatever its rank
          LimitFirst   \* defect: a node's limit wins over Low
VARIABLES online, other, limit, at, changes
vars == <<online, other, limit, at, changes>>

Drones == 1..Picks
Off == "off"
Load(n) == other[n] + Cardinality({d \in Drones : at[d] = n})
Count(n) == Cardinality({d \in Drones : at[d] = n})
Room(n) == Load(n) + 1 <= StartMax /\ Count(n) < limit[n]
Least(S) == {n \in S : \A m \in S : Load(n) <= Load(m)}

Init == /\ online = TRUE /\ changes = 0
        /\ other = [n \in Nodes |-> 0] /\ limit = [n \in Nodes |-> 2]
        /\ at = [d \in Drones |-> Off]

\* The world: players and other units load a node, an administrator sets a node's limit, the owner comes and goes.
World == /\ changes < Changes /\ changes' = changes + 1 /\ UNCHANGED at
         /\ \/ \E n \in Nodes, v \in {0, Budget - 1, Budget + 1} :
                  other' = [other EXCEPT ![n] = v] /\ UNCHANGED <<online, limit>>
            \/ \E n \in Nodes, v \in {0, 1, 2} :
                  limit' = [limit EXCEPT ![n] = v] /\ UNCHANGED <<online, other>>
            \/ online' = ~online /\ UNCHANGED <<other, limit>>

Keep == UNCHANGED <<online, other, limit, changes>>
Put(d, n) == at' = [at EXCEPT ![d] = n]

\* Up to Low: any node that takes drones, one under its limit first.
LowNodes == LET open == {n \in Nodes : limit[n] > 0}
                under == {n \in open : Count(n) < limit[n]}
            IN IF under # {} \/ LimitFirst THEN under ELSE open
LoadLow == \E d \in Drones : /\ online /\ d <= Low /\ at[d] = Off
                             /\ \E n \in Least(LowNodes) : Put(d, n)
                             /\ Keep
\* Above Low: only where there is room, the first pick first.
Start == \E d \in Drones : /\ online /\ d > Low /\ d <= High /\ at[d] = Off
                           /\ \A e \in 1..(d - 1) : at[e] # Off
                           /\ \E n \in Least({m \in Nodes : Room(m)}) : Put(d, n)
                           /\ Keep
\* A node over its budget or a player's limit there moves the last pick, or pauses it when no node has room.
Squeeze == \E n \in Nodes, d \in Drones :
             /\ online /\ at[d] = n
             /\ Load(n) > Budget \/ Count(n) > limit[n]
             /\ \A e \in Drones : at[e] = n => e <= d
             /\ LET room == {m \in Nodes \ {n} : Room(m)}
                    leave == IF limit[n] = 0 /\ d <= Low THEN LowNodes \ {n} ELSE room
                IN IF leave # {} THEN \E m \in Least(leave) : Put(d, m)
                   ELSE (d > Low \/ PauseAny) /\ Put(d, Off)
             /\ Keep
\* The normal rule: nobody is near and nothing keeps it.
Unload == \E d \in Drones : ~online /\ at[d] # Off /\ Put(d, Off) /\ Keep

Next == World \/ LoadLow \/ Start \/ Squeeze \/ Unload
Spec == Init /\ [][Next]_vars /\ WF_vars(LoadLow) /\ WF_vars(Start) /\ WF_vars(Squeeze) /\ WF_vars(Unload)

AtMostHigh == \A d \in Drones : d > High => at[d] = Off
\* An online owner's first Low are never paused.
LowStays == [][\A d \in 1..Low : at[d] # Off /\ at'[d] = Off => ~online]_vars
\* The world changes finitely often, so each of these is about what the plan reaches once it is quiet.
LowRuns == <>[](online /\ \E n \in Nodes : limit[n] > 0) => <>[](\A d \in 1..Low : at[d] # Off)
Settles == <>[][UNCHANGED at]_vars
OffUnloads == <>[](~online) => <>[](\A d \in Drones : at[d] = Off)
FullNodeSheds == \A n \in Nodes :
    <>[](online /\ Load(n) > Budget) => <>[](\A d \in Drones : at[d] = n => d <= Low)
=============================================================================
