---------------------------- MODULE KeepRunning ----------------------------
\* SE-3262: the units of one player that stay loaded with nobody near. Each costs one unit of load, and each node is on
\* a host of its own.
EXTENDS Integers, FiniteSets
CONSTANTS Nodes, Drones, Named, Antenna, Budget,   \* Antenna: those without a script or remote control
          StartMax,    \* a node takes a drone up to this load (85% of the budget)
          Changes,     \* how often the world outside the plan changes
          SlowStarts,  \* defect: a node that doesn't keep up takes drones too
          AnyFirst,    \* defect: the ones with the word have no precedence when a node gives up drones
          NoReserve,   \* defect: the room made for one with the word is open to all
          NoWait,      \* defect: a drone moves on while its new node still builds it
          NoQuiet,     \* defect: a drone moves on as soon as its new node has built it
          AllWait      \* defect: the higher ones wait with a drone that may not move on yet
VARIABLES online, other, slow, perPlayer, perHost, at, changes,
          fresh,       \* the drones that came to their node a moment ago: building them shows as load (SE-3335)
          recent       \* those and the ones that came some minutes ago: a move would build them again (SE-3358)
world == <<online, other, slow, perPlayer, perHost>>
vars == <<online, other, slow, perPlayer, perHost, at, changes, fresh, recent>>

Off == "off"
On == {d \in Drones : at[d] # Off}
Here(n) == {d \in Drones : at[d] = n}
Load(n) == other[n] + Cardinality(Here(n))
\* A node keeps up or doesn't, for good: the window that measures it is the self-test's.
Steady(n) == ~slow[n] \/ SlowStarts
Room(n) == Steady(n) /\ Load(n) + 1 <= StartMax /\ Cardinality(Here(n)) < perHost
Least(S) == {n \in S : \A m \in S : Load(n) <= Load(m)}
Rank(d) == IF d \in Named THEN 2 ELSE IF d \in Antenna THEN 0 ELSE 1
\* The ones that go first out of S.
Last(S) == {d \in S : AnyFirst \/ \A e \in S : Rank(d) <= Rank(e)}

Init == /\ online = TRUE /\ changes = 0 /\ perPlayer = Cardinality(Drones) /\ perHost = Cardinality(Drones)
        /\ other = [n \in Nodes |-> 0] /\ slow = [n \in Nodes |-> FALSE]
        /\ at = [d \in Drones |-> Off] /\ fresh = {} /\ recent = {}

World == /\ changes < Changes /\ changes' = changes + 1 /\ UNCHANGED <<at, fresh, recent>>
         /\ \/ \E n \in Nodes, v \in {0, StartMax - 1, Budget + 1} :
                  other' = [other EXCEPT ![n] = v] /\ UNCHANGED <<online, slow, perPlayer, perHost>>
            \/ \E n \in Nodes : slow' = [slow EXCEPT ![n] = ~@] /\ UNCHANGED <<online, other, perPlayer, perHost>>
            \/ \E v \in 0..2 : perPlayer' = v /\ UNCHANGED <<online, other, slow, perHost>>
            \/ \E v \in 0..2 : perHost' = v /\ UNCHANGED <<online, other, slow, perPlayer>>
            \/ online' = ~online /\ UNCHANGED <<other, slow, perPlayer, perHost>>

Keep == UNCHANGED <<world, changes>>
Put(d, n) == /\ at' = [at EXCEPT ![d] = n]
             /\ fresh' = IF n = Off THEN fresh \ {d} ELSE fresh \cup {d}
             /\ recent' = IF n = Off THEN recent \ {d} ELSE recent \cup {d}
\* The load has fallen to what the drone costs, and the node was watched for as long.
Settled == \E d \in fresh : fresh' = fresh \ {d} /\ UNCHANGED <<at, recent>> /\ Keep
Calm == \E d \in recent \ fresh : recent' = recent \ {d} /\ UNCHANGED <<at, fresh>> /\ Keep

Waits(d) == online /\ at[d] = Off
CanStart == online /\ Cardinality(On) < perPlayer /\ \E n \in Nodes : Room(n)
Start == \E d \in Drones : /\ Waits(d) /\ CanStart
                           /\ NoReserve \/ \A e \in Drones : Waits(e) => Rank(e) <= Rank(d)
                           /\ \E n \in Least({m \in Nodes : Room(m)}) : Put(d, n)
                           /\ Keep
\* Without room for one, a lower one pauses where that can make the room.
MakeRoom == \E d \in Drones, n \in Nodes :
              /\ Waits(d) /\ ~CanStart /\ perPlayer > 0 /\ perHost > 0
              /\ \A e \in Drones : Waits(e) => Rank(e) <= Rank(d)
              /\ LET lower == {e \in Here(n) : Rank(e) < Rank(d)}
                 IN /\ Steady(n) /\ other[n] + Cardinality(Here(n) \ lower) + 1 <= StartMax
                    /\ \E e \in Last(lower) : Put(e, Off)
              /\ Keep
\* Over the budget: to a node with room, else it stays. A node that doesn't keep up: the same, else it pauses.
\* The one to go has to be on the node for a while, and the higher ones wait with it. One that came some minutes ago
\* doesn't move on: where the node keeps up, the higher ones go instead, and where it doesn't, that one pauses.
Stays(n) == IF slow[n] \/ NoQuiet \/ NoWait \/ AllWait THEN {} ELSE Here(n) \cap (recent \ fresh)
Away(n) == {m \in Nodes \ {n} : Room(m)}
SqueezeAt(n) == \E d \in Last(Here(n) \ Stays(n)) :
             /\ online /\ (slow[n] \/ Load(n) > Budget \/ (NoWait /\ d \in fresh))
             /\ d \notin fresh \/ NoWait
             /\ LET room == IF d \notin recent \/ NoQuiet \/ NoWait THEN Away(n) ELSE {}
                IN IF room # {} THEN \E m \in Least(room) : Put(d, m) ELSE slow[n] /\ Put(d, Off)
             /\ Keep
Squeeze == \E n \in Nodes : SqueezeAt(n)
Trim == /\ online
        /\ \/ Cardinality(On) > perPlayer /\ \E d \in Last(On) : Put(d, Off)
           \/ \E n \in Nodes : Cardinality(Here(n)) > perHost /\ \E d \in Last(Here(n)) : Put(d, Off)
        /\ Keep
\* The normal rule: nobody is near and nothing keeps it.
Unload == \E d \in On : ~online /\ Put(d, Off) /\ Keep

Next == World \/ Start \/ MakeRoom \/ Squeeze \/ Trim \/ Unload \/ Settled \/ Calm
Spec == Init /\ [][Next]_vars /\ WF_vars(Start) /\ WF_vars(MakeRoom) /\ WF_vars(Squeeze) /\ WF_vars(Trim) /\ WF_vars(Unload) /\ WF_vars(Settled) /\ WF_vars(Calm)

\* One leaves only a node that has none of a lower rank, but for those that may not move on yet. It pauses only without any.
NamedLast == [][\A d \in Drones : at[d] # Off /\ at'[d] # at[d] =>
                  ~online \/ \A e \in Here(at[d]) : Rank(e) >= Rank(d) \/ (at'[d] # Off /\ e \in recent)]_vars
\* A node over its budget can give away a drone that has been there for long, whatever came after it.
GivesAway == \A n \in Nodes :
               /\ online /\ ~slow[n] /\ Load(n) > Budget /\ Here(n) \cap fresh = {} /\ Here(n) \ recent # {}
               /\ Away(n) # {}
               => ENABLED SqueezeAt(n)
\* A drone moves only off a node that is slow or over the budget without the cost of building drones, and not soon again.
MovesForLoad == [][\A d \in Drones : LET n == at[d] IN
                     n # Off /\ at'[d] \notin {Off, n} => d \notin recent /\ (slow[n] \/ Load(n) > Budget)]_vars
StartsOnRoom == [][\A d \in Drones : at[d] = Off /\ at'[d] # Off => ~slow[at'[d]] /\ Load(at'[d]) < StartMax]_vars
\* The world changes finitely often, so each of these is about what the plan reaches once it is quiet.
Settles == <>[][UNCHANGED at]_vars
Limits == <>[](Cardinality(On) <= perPlayer /\ \A n \in Nodes : Cardinality(Here(n)) <= perHost)
OffUnloads == <>[](~online) => <>[](On = {})
SlowSheds == \A n \in Nodes : <>[](slow[n]) => <>[](Here(n) = {})
NamedRun == (\E n \in Nodes : <>[](online /\ perPlayer > 0 /\ perHost > 0 /\ ~slow[n] /\ other[n] < StartMax))
                => <>[](Named \cap On # {})
=============================================================================
