---------------------------- MODULE KeepRunning ----------------------------
\* SE-3262: the units of one player that stay loaded with nobody near. Each costs one unit of load, and each node is on
\* a host of its own.
EXTENDS Integers, FiniteSets
CONSTANTS Nodes, Drones, Named, Budget,
          StartMax,    \* a node takes a drone up to this load (85% of the budget)
          Changes,     \* how often the world outside the plan changes
          SlowStarts,  \* defect: a node that doesn't keep up takes drones too
          AnyFirst,    \* defect: the ones with the word have no precedence when a node gives up drones
          NoReserve    \* defect: the room made for one with the word is open to all
VARIABLES online, other, slow, perPlayer, perHost, at, changes
world == <<online, other, slow, perPlayer, perHost>>
vars == <<online, other, slow, perPlayer, perHost, at, changes>>

Off == "off"
On == {d \in Drones : at[d] # Off}
Here(n) == {d \in Drones : at[d] = n}
Load(n) == other[n] + Cardinality(Here(n))
\* A node keeps up or doesn't, for good: the window that measures it is the self-test's.
Steady(n) == ~slow[n] \/ SlowStarts
Room(n) == Steady(n) /\ Load(n) + 1 <= StartMax /\ Cardinality(Here(n)) < perHost
Least(S) == {n \in S : \A m \in S : Load(n) <= Load(m)}
\* The ones that go first out of S.
Last(S) == IF S \ Named # {} /\ ~AnyFirst THEN S \ Named ELSE S

Init == /\ online = TRUE /\ changes = 0 /\ perPlayer = Cardinality(Drones) /\ perHost = Cardinality(Drones)
        /\ other = [n \in Nodes |-> 0] /\ slow = [n \in Nodes |-> FALSE]
        /\ at = [d \in Drones |-> Off]

World == /\ changes < Changes /\ changes' = changes + 1 /\ UNCHANGED at
         /\ \/ \E n \in Nodes, v \in {0, StartMax - 1, Budget + 1} :
                  other' = [other EXCEPT ![n] = v] /\ UNCHANGED <<online, slow, perPlayer, perHost>>
            \/ \E n \in Nodes : slow' = [slow EXCEPT ![n] = ~@] /\ UNCHANGED <<online, other, perPlayer, perHost>>
            \/ \E v \in 0..2 : perPlayer' = v /\ UNCHANGED <<online, other, slow, perHost>>
            \/ \E v \in 0..2 : perHost' = v /\ UNCHANGED <<online, other, slow, perPlayer>>
            \/ online' = ~online /\ UNCHANGED <<other, slow, perPlayer, perHost>>

Keep == UNCHANGED <<world, changes>>
Put(d, n) == at' = [at EXCEPT ![d] = n]

Waits(d) == online /\ at[d] = Off
CanStart == online /\ Cardinality(On) < perPlayer /\ \E n \in Nodes : Room(n)
Start == \E d \in Drones : /\ Waits(d) /\ CanStart
                           /\ d \in Named \/ NoReserve \/ \A e \in Named : ~Waits(e)
                           /\ \E n \in Least({m \in Nodes : Room(m)}) : Put(d, n)
                           /\ Keep
\* Without room for one with the word, one without it pauses where that can make the room.
MakeRoom == \E d \in Named, n \in Nodes :
              /\ Waits(d) /\ ~CanStart /\ perPlayer > 0 /\ perHost > 0
              /\ Steady(n) /\ other[n] + Cardinality(Here(n) \cap Named) + 1 <= StartMax
              /\ \E e \in Here(n) \ Named : Put(e, Off)
              /\ Keep
\* Over the budget: to a node with room, else it stays. A node that doesn't keep up: the same, else it pauses.
Squeeze == \E n \in Nodes : \E d \in Last(Here(n)) :
             /\ online /\ (slow[n] \/ Load(n) > Budget)
             /\ LET room == {m \in Nodes \ {n} : Room(m)}
                IN IF room # {} THEN \E m \in Least(room) : Put(d, m) ELSE slow[n] /\ Put(d, Off)
             /\ Keep
Trim == /\ online
        /\ \/ Cardinality(On) > perPlayer /\ \E d \in Last(On) : Put(d, Off)
           \/ \E n \in Nodes : Cardinality(Here(n)) > perHost /\ \E d \in Last(Here(n)) : Put(d, Off)
        /\ Keep
\* The normal rule: nobody is near and nothing keeps it.
Unload == \E d \in On : ~online /\ Put(d, Off) /\ Keep

Next == World \/ Start \/ MakeRoom \/ Squeeze \/ Trim \/ Unload
Spec == Init /\ [][Next]_vars /\ WF_vars(Start) /\ WF_vars(MakeRoom) /\ WF_vars(Squeeze) /\ WF_vars(Trim) /\ WF_vars(Unload)

\* One with the word leaves only a node that has none without it.
NamedLast == [][\A d \in Named : at[d] # Off /\ at'[d] # at[d] => ~online \/ Here(at[d]) \subseteq Named]_vars
StartsOnRoom == [][\A d \in Drones : at[d] = Off /\ at'[d] # Off => ~slow[at'[d]] /\ Load(at'[d]) < StartMax]_vars
\* The world changes finitely often, so each of these is about what the plan reaches once it is quiet.
Settles == <>[][UNCHANGED at]_vars
Limits == <>[](Cardinality(On) <= perPlayer /\ \A n \in Nodes : Cardinality(Here(n)) <= perHost)
OffUnloads == <>[](~online) => <>[](On = {})
SlowSheds == \A n \in Nodes : <>[](slow[n]) => <>[](Here(n) = {})
NamedRun == (\E n \in Nodes : <>[](online /\ perPlayer > 0 /\ perHost > 0 /\ ~slow[n] /\ other[n] < StartMax))
                => <>[](Named \cap On # {})
=============================================================================
