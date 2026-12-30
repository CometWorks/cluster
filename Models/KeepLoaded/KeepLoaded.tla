----------------------------- MODULE KeepLoaded -----------------------------
(* SE-3366: a shipyard and its station stay loaded while the shipyard is in use. See README.md. *)
EXTENDS Naturals

CONSTANTS
    Orders,      \* how many entries the queue gets
    Visits,      \* how often a player comes
    Failures,    \* how often a process dies, the Gateway restarts or the units are parked
    Hold,        \* FALSE: before SE-3366
    LoadsOffline,\* FALSE: the hold only keeps what is loaded
    Lapses,      \* FALSE: the Gateway holds until told otherwise
    Backstop,    \* FALSE: a queue that stands still counts forever
    MayStick,    \* an entry may never finish
    MayStayDown  \* the World Authority may not come back

VARIABLES
    queue,       \* entries of the queue, a finished ship in the build space among them; the World Authority's save
    ordered,     \* entries ever made
    stuck,       \* the first entry never finishes
    given,       \* the World Authority no longer counts the queue, it stood still too long
    loaded,      \* [Units -> BOOLEAN]
    near,        \* a player is near
    visits,
    wa,          \* "up", "down" or "gone" (for good)
    held,        \* the Gateway's list has the two
    failures

vars == <<queue, ordered, stuck, given, loaded, near, visits, wa, held, failures>>
Units == {"station", "yard"}
AllLoaded == \A u \in Units : loaded[u]
InUse == queue > 0 /\ ~given

TypeOK ==
    /\ queue \in 0..Orders /\ ordered \in 0..Orders
    /\ stuck \in BOOLEAN /\ given \in BOOLEAN /\ near \in BOOLEAN /\ held \in BOOLEAN
    /\ loaded \in [Units -> BOOLEAN]
    /\ wa \in {"up", "down", "gone"}
    /\ failures \in 0..Failures /\ visits \in 0..Visits

Init ==
    /\ queue = 0 /\ ordered = 0 /\ stuck = FALSE /\ given = FALSE
    /\ loaded = [u \in Units |-> FALSE]
    /\ near = FALSE /\ visits = 0 /\ wa = "up" /\ held = FALSE /\ failures = 0

\* --- players ---
Come == visits < Visits /\ ~near /\ near' = TRUE /\ visits' = visits + 1
        /\ UNCHANGED <<queue, ordered, stuck, given, loaded, wa, held, failures>>
Leave == near /\ near' = FALSE
         /\ UNCHANGED <<queue, ordered, stuck, given, loaded, wa, held, failures, visits>>
Order ==
    /\ near /\ AllLoaded /\ wa = "up" /\ ordered < Orders
    /\ queue' = queue + 1 /\ ordered' = ordered + 1 /\ given' = FALSE
    /\ stuck' \in (IF MayStick /\ queue = 0 THEN BOOLEAN ELSE {stuck})
    /\ UNCHANGED <<loaded, near, wa, held, failures, visits>>

\* --- the shipyard: the next entry starts, ends and its ship leaves only with both grids simulated ---
Work ==
    /\ queue > 0 /\ ~stuck /\ AllLoaded /\ wa = "up"
    /\ queue' = queue - 1 /\ given' = FALSE
    /\ UNCHANGED <<ordered, stuck, loaded, near, wa, held, failures, visits>>
GiveUp ==
    /\ Backstop /\ stuck /\ wa = "up" /\ ~given /\ given' = TRUE
    /\ UNCHANGED <<queue, ordered, stuck, loaded, near, wa, held, failures, visits>>

\* --- the hold ---
Tell ==
    /\ Hold /\ wa = "up" /\ held # InUse /\ held' = InUse
    /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, failures, visits>>
Lapse ==
    /\ Lapses /\ wa # "up" /\ held /\ held' = FALSE
    /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, failures, visits>>

\* --- placement ---
Load(u) ==
    /\ ~loaded[u] /\ (near \/ (held /\ LoadsOffline))
    /\ loaded' = [loaded EXCEPT ![u] = TRUE]
    /\ UNCHANGED <<queue, ordered, stuck, given, near, wa, held, failures, visits>>
Unload(u) ==
    /\ loaded[u] /\ ~near /\ ~held
    /\ loaded' = [loaded EXCEPT ![u] = FALSE]
    /\ UNCHANGED <<queue, ordered, stuck, given, near, wa, held, failures, visits>>

\* --- failures ---
Fail == failures < Failures /\ failures' = failures + 1
GatewayRestart == Fail /\ held /\ held' = FALSE
                  /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, wa, visits>>
\* A node's death or a stop: its units come back loaded, or offline when they had been parked
NodeLost == Fail /\ \E u \in Units : loaded[u] /\ loaded' = [loaded EXCEPT ![u] = FALSE]
            /\ UNCHANGED <<queue, ordered, stuck, given, near, wa, held, visits>>
WaLost == Fail /\ wa = "up" /\ wa' \in (IF MayStayDown THEN {"down", "gone"} ELSE {"down"})
          /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, held, visits>>
WaBack == wa = "down" /\ wa' = "up"
          /\ UNCHANGED <<queue, ordered, stuck, given, loaded, near, held, failures, visits>>

Next ==
    \/ Come \/ Leave \/ Order \/ Work \/ GiveUp \/ Tell \/ Lapse
    \/ \E u \in Units : Load(u) \/ Unload(u)
    \/ GatewayRestart \/ NodeLost \/ WaLost \/ WaBack

Spec == Init /\ [][Next]_vars
        /\ WF_vars(Leave) /\ SF_vars(Work) /\ WF_vars(GiveUp) /\ WF_vars(Tell) /\ WF_vars(Lapse)
        /\ WF_vars(WaBack) /\ \A u \in Units : WF_vars(Load(u)) /\ WF_vars(Unload(u))

\* S1: nothing the Gateway holds is unloaded for idleness
HeldStays == [][\A u \in Units : (held /\ held' /\ failures' = failures) => (loaded[u] => loaded'[u])]_vars
\* L1: the queue is worked off, though every player leaves for good
QueueEnds == <>[](queue = 0 \/ stuck \/ wa = "gone")
\* L2: in the end nothing stays loaded, whatever happened
EndsOffline == <>[](\A u \in Units : ~loaded[u])
=============================================================================
