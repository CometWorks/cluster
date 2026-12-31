----------------------------- MODULE KeepLoaded -----------------------------
(* SE-3366: a shipyard and its station stay loaded while the shipyard is in use. See README.md. *)
EXTENDS Naturals

CONSTANTS
    Orders,      \* how many entries the queue gets
    Visits,      \* how often a player comes
    Failures,    \* how often a process dies, the Gateway restarts or the units are parked
    Hold,        \* FALSE: before SE-3366
    LoadsOffline,\* FALSE: the hold only keeps what is loaded
    Joins,       \* FALSE: the two may run on different nodes for good
    Lapses,      \* FALSE: the Gateway holds until told otherwise
    Drops,       \* FALSE: the World Authority repeats the list of a plugin that no longer speaks
    Backstop,    \* FALSE: a queue that stands still counts forever
    MayStick,    \* an entry may never finish
    MayStop,     \* the plugin may stop while the World Authority runs on
    MayStayDown  \* the World Authority may not come back

VARIABLES
    queue,       \* entries of the queue, a finished ship in the build space among them; the World Authority's save
    ordered,     \* entries ever made
    stuck,       \* the first entry never finishes
    given,       \* the World Authority no longer counts the queue, it stood still too long
    loaded,      \* [Units -> BOOLEAN]
    apart,       \* the two are on different nodes
    near,        \* a player is near
    visits,
    wa,          \* "up", "down" or "gone" (for good)
    speaks,      \* the plugin tells the World Authority its list
    said,        \* the last list has the two
    held,        \* the Gateway's list has the two
    failures

vars == <<queue, ordered, stuck, given, loaded, apart, near, visits, wa, speaks, said, held, failures>>
Units == {"station", "yard"}
AllLoaded == \A u \in Units : loaded[u]
InUse == queue > 0 /\ ~given

TypeOK ==
    /\ queue \in 0..Orders /\ ordered \in 0..Orders
    /\ stuck \in BOOLEAN /\ given \in BOOLEAN /\ near \in BOOLEAN /\ held \in BOOLEAN /\ apart \in BOOLEAN
    /\ speaks \in BOOLEAN /\ said \in BOOLEAN
    /\ loaded \in [Units -> BOOLEAN]
    /\ wa \in {"up", "down", "gone"}
    /\ failures \in 0..Failures /\ visits \in 0..Visits

Init ==
    /\ queue = 0 /\ ordered = 0 /\ stuck = FALSE /\ given = FALSE
    /\ loaded = [u \in Units |-> FALSE]
    /\ apart = FALSE /\ near = FALSE /\ visits = 0 /\ wa = "up" /\ speaks = TRUE /\ said = FALSE /\ held = FALSE /\ failures = 0

\* --- players ---
Come == visits < Visits /\ ~near /\ near' = TRUE /\ visits' = visits + 1
        /\ UNCHANGED <<queue, ordered, stuck, given, loaded, wa, held, failures, apart, speaks, said>>
Leave == near /\ near' = FALSE
         /\ UNCHANGED <<queue, ordered, stuck, given, loaded, wa, held, failures, visits, apart, speaks, said>>
Order ==
    /\ near /\ AllLoaded /\ wa = "up" /\ ordered < Orders
    /\ queue' = queue + 1 /\ ordered' = ordered + 1 /\ given' = FALSE
    /\ stuck' \in (IF MayStick /\ queue = 0 THEN BOOLEAN ELSE {stuck})
    /\ UNCHANGED <<loaded, near, wa, held, failures, visits, apart, speaks, said>>

\* --- the shipyard: the next entry starts, ends and its ship leaves only with both grids on one node ---
Work ==
    /\ queue > 0 /\ ~stuck /\ AllLoaded /\ ~apart /\ wa = "up"
    /\ queue' = queue - 1 /\ given' = FALSE
    /\ UNCHANGED <<ordered, stuck, loaded, near, wa, held, failures, visits, apart, speaks, said>>
GiveUp ==
    /\ Backstop /\ stuck /\ wa = "up" /\ speaks /\ ~given /\ given' = TRUE
    /\ UNCHANGED <<queue, ordered, stuck, loaded, near, wa, held, failures, visits, apart, speaks, said>>

\* --- the hold ---
Say ==
    /\ Hold /\ wa = "up" /\ speaks /\ said # InUse /\ said' = InUse
    /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, speaks, held, failures, visits, apart>>
Silent ==
    /\ Drops /\ wa = "up" /\ ~speaks /\ said /\ said' = FALSE
    /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, speaks, held, failures, visits, apart>>
Tell ==
    /\ wa = "up" /\ held # said /\ held' = said
    /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, failures, visits, apart, speaks, said>>
Lapse ==
    /\ Lapses /\ wa # "up" /\ held /\ held' = FALSE
    /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, failures, visits, apart, speaks, said>>

\* --- placement ---
Load(u) ==
    /\ ~loaded[u] /\ (near \/ (held /\ LoadsOffline))
    /\ loaded' = [loaded EXCEPT ![u] = TRUE]
    /\ UNCHANGED <<queue, ordered, stuck, given, near, wa, held, failures, visits, apart, speaks, said>>
Unload(u) ==
    /\ loaded[u] /\ ~near /\ ~held
    /\ loaded' = [loaded EXCEPT ![u] = FALSE]
    /\ UNCHANGED <<queue, ordered, stuck, given, near, wa, held, failures, visits, apart, speaks, said>>

\* A loaded pair comes onto one node while the Gateway holds it and nobody is near
Join == Joins /\ apart /\ held /\ ~near /\ apart' = FALSE
        /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, held, failures, visits, speaks, said>>

\* --- failures ---
Fail == failures < Failures /\ failures' = failures + 1
GatewayRestart == Fail /\ held /\ held' = FALSE
                  /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, visits, apart, speaks, said>>
\* A node's death or a stop: its units come back loaded, or offline when they had been parked
NodeLost == Fail /\ \E u \in Units : loaded[u] /\ loaded' = [loaded EXCEPT ![u] = FALSE]
            /\ UNCHANGED <<queue, ordered, stuck, given, near, wa, held, visits, apart, speaks, said>>
\* The units of a lost node go to two nodes, or one follows a summons
Part == Fail /\ AllLoaded /\ ~apart /\ apart' = TRUE
        /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, held, visits, speaks, said>>
PluginStops == MayStop /\ Fail /\ wa = "up" /\ speaks /\ speaks' = FALSE
               /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, said, held, visits, apart>>
WaLost == Fail /\ wa = "up" /\ wa' \in (IF MayStayDown THEN {"down", "gone"} ELSE {"down"}) /\ said' = FALSE
          /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, held, visits, apart, speaks>>
\* Its plugin runs again and speaks before the World Authority tells the Gateway anything
WaBack == wa = "down" /\ wa' = "up" /\ speaks' = TRUE /\ said' = (Hold /\ InUse)
          /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, held, failures, visits, apart>>

Next ==
    \/ Come \/ Leave \/ Order \/ Work \/ GiveUp \/ Say \/ Silent \/ Tell \/ Lapse
    \/ \E u \in Units : Load(u) \/ Unload(u)
    \/ Join \/ GatewayRestart \/ NodeLost \/ Part \/ PluginStops \/ WaLost \/ WaBack

Spec == Init /\ [][Next]_vars
        /\ WF_vars(Leave) /\ SF_vars(Work) /\ WF_vars(GiveUp) /\ WF_vars(Say) /\ WF_vars(Silent) /\ WF_vars(Tell) /\ WF_vars(Lapse)
        /\ WF_vars(WaBack) /\ WF_vars(Join) /\ \A u \in Units : WF_vars(Load(u)) /\ WF_vars(Unload(u))

\* S1: nothing the Gateway holds is unloaded for idleness
HeldStays == [][\A u \in Units : (held /\ held' /\ failures' = failures) => (loaded[u] => loaded'[u])]_vars
\* L1: the queue is worked off, though every player leaves for good, unless who tells the Gateway is gone
QueueEnds == <>[](queue = 0 \/ stuck \/ wa = "gone" \/ ~speaks)
\* L2: in the end nothing stays loaded, whatever happened
EndsOffline == <>[](\A u \in Units : ~loaded[u])
=============================================================================
