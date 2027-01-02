---------------------------- MODULE ContactSwarm ----------------------------
(* SE-3476: units that contact courses link come onto one node and stay there. See README.md. *)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Free,        \* the units that fly, 1..n
    Stations,    \* units that never move, numbers above those
    Nodes,       \* 1..n
    RegionOf,    \* [Nodes -> region]
    Crewed,      \* the free units with a player aboard
    MinUnits,    \* so many linked units are a swarm
    Swarm,       \* FALSE: before SE-3476, each pair picks its keeper by itself
    FitsWhole,   \* FALSE: a node has room as long as it is not full now, whatever of the swarm is still to come
    Hold,        \* FALSE: the other rules may take a unit out of a swarm
    Courses,     \* how many pairs are on a contact course at once
    Others,      \* how often another rule moves a unit
    Loads        \* how often the load of a node changes

VARIABLES
    at,          \* [Units -> Nodes], the unit's owner
    grant,       \* [Units -> Nodes \cup {0}], where it is on its way to
    course,      \* the pairs on a contact course now
    links,       \* the pairs that are or were not long ago
    room,        \* [Nodes -> BOOLEAN], whether the node stays in its budget with a whole swarm
    brought,     \* the units the contact rule moved
    others, loads,
    moves        \* [Free -> 0..2], the contact rule's moves of each unit since the swarms last changed

TwoRegions == [n \in Nodes |-> IF n = 1 THEN "us" ELSE "eu"]

vars == <<at, grant, course, links, room, brought, others, loads, moves>>
world == <<course, links, room, others, loads>>
Units == Free \cup Stations
Pairs == {p \in SUBSET Units : Cardinality(p) = 2 /\ p \cap Free # {}}

Goes(u) == IF grant[u] # 0 THEN grant[u] ELSE at[u]

RECURSIVE Reach(_, _)
Reach(set, ls) ==
    LET next == set \cup UNION {p \in ls : p \subseteq Free /\ p \cap set # {}}
    IN IF next = set THEN set ELSE Reach(next, ls)
GroupIn(u, ls) == Reach({u}, ls)
Group(u) == GroupIn(u, links)
InSwarm(u) == u \in Free /\ Cardinality(Group(u)) >= MinUnits
AnchorsIn(g, ls) == {s \in Stations : \E u \in g : {u, s} \in ls}

Min(S) == CHOOSE x \in S : \A y \in S : x <= y
On(g, n) == {u \in g : Goes(u) = n}
Players(g, n) == Cardinality({u \in g \cap Crewed : RegionOf[Goes(u)] = RegionOf[n]})
Fits(g, n) == IF FitsWhole THEN room[n] ELSE Cardinality(On(g, n)) < 2

\* UnitSwarms.NodeOf: the region with more players, then room, then most of the swarm, then the name.
Better(g, a, b) ==
    LET pa == Players(g, a)  pb == Players(g, b)
        fa == Fits(g, a)     fb == Fits(g, b)
        ca == Cardinality(On(g, a))  cb == Cardinality(On(g, b))
    IN \/ pa > pb
       \/ pa = pb /\ fa /\ ~fb
       \/ pa = pb /\ fa = fb /\ ca > cb
       \/ pa = pb /\ fa = fb /\ ca = cb /\ a <= b
SwarmNode(g) ==
    LET anchors == AnchorsIn(g, links)
        hosts == {n \in Nodes : On(g, n) # {}}
    IN IF anchors # {} THEN at[Min(anchors)]
       ELSE CHOOSE a \in hosts : \A b \in hosts : Better(g, a, b)

Docks(u) == \E s \in Stations : {u, s} \in course

TypeOK ==
    /\ at \in [Units -> Nodes] /\ grant \in [Units -> Nodes \cup {0}]
    /\ course \subseteq links /\ links \subseteq Pairs
    /\ room \in [Nodes -> BOOLEAN] /\ brought \subseteq Free
    /\ others \in 0..Others /\ loads \in 0..Loads /\ moves \in [Free -> 0..2]

Init ==
    /\ at \in [Units -> Nodes] /\ grant = [u \in Units |-> 0]
    /\ course = {} /\ links = {} /\ brought = {}
    /\ room \in [Nodes -> BOOLEAN]
    /\ others = 0 /\ loads = 0 /\ moves = [u \in Free |-> 0]

\* The count starts again for every unit whose swarm got other units or another station.
Recount(ls) ==
    moves' = [u \in Free |->
        IF GroupIn(u, ls) = Group(u) /\ AnchorsIn(GroupIn(u, ls), ls) = AnchorsIn(Group(u), links)
        THEN moves[u] ELSE 0]

\* --- the units fly ---
Meet(p) ==
    /\ p \notin course /\ Cardinality(course) < Courses
    /\ course' = course \cup {p} /\ links' = links \cup {p} /\ Recount(links')
    /\ UNCHANGED <<at, grant, room, brought, others, loads>>
Part(p) ==
    /\ p \in course /\ course' = course \ {p}
    /\ UNCHANGED <<at, grant, links, room, brought, others, loads, moves>>
\* unit.contactQuietSeconds after the course ended
Forget(p) ==
    /\ p \in links \ course /\ links' = links \ {p} /\ Recount(links')
    /\ brought' = {u \in brought : \E q \in links' : u \in q}
    /\ UNCHANGED <<at, grant, course, room, others, loads>>
Load(n) ==
    /\ loads < Loads /\ loads' = loads + 1
    /\ room' = [room EXCEPT ![n] = ~@] /\ moves' = [u \in Free |-> 0]
    /\ UNCHANGED <<at, grant, course, links, brought, others>>

\* --- placement ---
Give(u, n) ==
    /\ grant[u] = 0 /\ n # at[u]
    /\ grant' = [grant EXCEPT ![u] = n]
    /\ brought' = brought \cup {u}
    /\ moves' = [moves EXCEPT ![u] = IF @ = 2 THEN 2 ELSE @ + 1]
    /\ UNCHANGED <<at, course, links, room, others, loads>>
ByPair(p) ==
    LET keeper == IF p \cap Stations # {} THEN CHOOSE s \in p : s \in Stations ELSE Min(p)
        mover == CHOOSE u \in p : u # keeper
    IN /\ grant[keeper] = 0
       /\ Give(mover, at[keeper])
BySwarm(p, u) ==
    LET n == SwarmNode(Group(u)) IN
    /\ ~Docks(u)
    /\ \E v \in Group(u) \cup AnchorsIn(Group(u), links) : at[v] = n /\ grant[v] = 0
    /\ Give(u, n)
Contact(u) ==
    \E p \in course :
        /\ u \in p /\ \E v \in p : at[v] # at[u]
        /\ IF Swarm /\ p \subseteq Free /\ InSwarm(u) THEN BySwarm(p, u) ELSE ByPair(p) /\ grant'[u] # grant[u]
\* the nearest player, the balancer
Other(u, n) ==
    /\ others < Others /\ others' = others + 1
    /\ grant[u] = 0 /\ n # at[u]
    /\ ~(Hold /\ (Group(u) \cap brought) # {})
    /\ grant' = [grant EXCEPT ![u] = n]
    /\ UNCHANGED <<at, course, links, room, brought, loads, moves>>

Arrive(u) ==
    /\ grant[u] # 0
    /\ at' = [at EXCEPT ![u] = grant[u]] /\ grant' = [grant EXCEPT ![u] = 0]
    /\ UNCHANGED <<course, links, room, brought, others, loads, moves>>

Next ==
    \/ \E p \in Pairs : Meet(p) \/ Part(p) \/ Forget(p)
    \/ \E n \in Nodes : Load(n) \/ \E u \in Free : Other(u, n)
    \/ \E u \in Free : Contact(u) \/ Arrive(u)
Spec == Init /\ [][Next]_vars /\ \A u \in Free : WF_vars(Contact(u)) /\ WF_vars(Arrive(u))

\* S1: while a swarm stays the same, the contact rule moves a unit of it once at most.
OneMove == \A u \in Free : InSwarm(u) => moves[u] <= 1
\* S2: a swarm is not sent out of the region its players are in, unless to a station.
PlayersStay ==
    [][\A u \in Free :
        (Swarm /\ InSwarm(u) /\ moves'[u] > moves[u] /\ AnchorsIn(Group(u), links) = {} /\ Players(Group(u), grant'[u]) = 0)
            => \A n \in Nodes : Players(Group(u), n) = 0]_vars
\* L1: units of a swarm on a contact course that lasts end up on one node.
Together == \A p \in course : (p \subseteq Free /\ \A u \in p : InSwarm(u)) => \E n \in Nodes : \A u \in p : at[u] = n
ComesTogether == (<>[][FALSE]_world) => <>[]Together
=============================================================================
