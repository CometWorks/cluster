--------------------------- MODULE StartWait ---------------------------
\* SE-3008: where a unit that was loaded at the stop starts after a restart, and where its player joins.
\* SE-3439: how several such units are divided over the nodes of their region.
EXTENDS Naturals
CONSTANTS Nodes,    \* the regular node slots
          Home,     \* those in the unit's region
          Spares,   \* the hot spares
          Starters, \* the slots whose node registers in this start; the rest stay down
          Units,    \* the units loaded at the stop, none near another
          Planned,  \* the slots the node plan wants: those the Registry waits for
          Wait,     \* TRUE (SE-3008): a unit waits for a regular node of its region until the deadline
          Split     \* TRUE (SE-3439): it waits for all planned ones until then, and the units are divided
VARIABLES up, expired, owner, late, session
vars == <<up, expired, owner, late, session>>
None == "none"

\* A new Registry process: no node of the old run is left, the unit's row names a lost owner, and the player
\* who was aboard is logged off.
Init == up = {} /\ expired = FALSE /\ owner = [u \in Units |-> None] /\ late = FALSE
        /\ session = [u \in Units |-> None]

\* GatewayRegistry.Register: the nodes register in any order.
Register(n) == /\ n \in Starters \ up
               /\ up' = up \cup {n}
               /\ UNCHANGED <<expired, owner, late, session>>

\* StartWaitHolds: unit.startWaitSeconds after the first registration.
Expire == /\ up # {} /\ ~expired
          /\ expired' = TRUE
          /\ UNCHANGED <<up, owner, late, session>>

Preferred == (up \cap Home) \ Spares
\* ReassignTarget's order: the unit's region first, there a regular node before a spare; then the other regions.
Ordered == IF Preferred # {} THEN Preferred
           ELSE IF up \cap Home # {} THEN up \cap Home
           ELSE IF up \ Spares # {} THEN up \ Spares
           ELSE up
Waiting == {u \in Units : owner[u] = None}
\* ReconcileUnits, ReassignTarget: the sweep gives the units to a node. With Wait, only to a regular node of their
\* region until the deadline.
Reassign(n) == /\ ~(Split /\ Preferred # {})
               /\ Waiting # {} /\ n \in Ordered
               /\ Wait /\ ~expired => n \in Preferred
               /\ owner' = [u \in Units |-> IF owner[u] = None THEN n ELSE owner[u]]
               /\ late' = expired
               /\ UNCHANGED <<up, expired, session>>

\* StartTargets: the sweep that divides them. All nodes the plan wants are up, or the deadline has passed. By load no
\* node gets a second unit while another has none.
Missing == ((Planned \cap Home) \ Spares) \ up
Divided(f) == \A n \in Preferred : (\A u \in Units : f[u] # n) =>
                  \A u, v \in Units : u # v => f[u] # f[v]
Divide == /\ Split /\ Waiting = Units /\ Preferred # {}
          /\ Missing = {} \/ expired
          /\ \E f \in [Units -> Preferred] : Divided(f) /\ owner' = f
          /\ late' = expired
          /\ UNCHANGED <<up, expired, session>>

\* ResolveCharacterRoute: a body aboard a unit joins the unit's owner; without one the join is held.
Join(u) == /\ session[u] = None /\ owner[u] # None
           /\ session' = [session EXCEPT ![u] = owner[u]]
           /\ UNCHANGED <<up, expired, owner, late>>

Next == (\E n \in Nodes : Register(n) \/ Reassign(n)) \/ Divide \/ Expire \/ (\E u \in Units : Join(u))

Spec == Init /\ [][Next]_vars
        /\ WF_vars(Expire) /\ WF_vars(Divide)
        /\ (\A u \in Units : WF_vars(Join(u)))
        /\ (\A n \in Nodes : WF_vars(Register(n)))
        /\ WF_vars(\E n \in Nodes : Reassign(n))

TypeOK == /\ up \subseteq Starters /\ expired \in BOOLEAN /\ late \in BOOLEAN
          /\ owner \in [Units -> Nodes \cup {None}] /\ session \in [Units -> Nodes \cup {None}]

\* Before the deadline a unit starts on a regular node of its region only.
StartsInRegion == \A u \in Units : owner[u] # None => (owner[u] \in Home \ Spares \/ late)
\* A player is on a hot spare only by the fallback after the deadline.
NotOnSpare == \A u \in Units : session[u] \in Spares => late
\* A player joins where its unit is: the start gives each unit an owner once.
WithUnit == \A u \in Units : session[u] # None => session[u] = owner[u]
\* Before the deadline no planned node of the region stays empty while another one gets two units.
Spread == (owner # [u \in Units |-> None] /\ ~late) =>
              \A n \in (Planned \cap Home) \ Spares : (\A u \in Units : owner[u] # n) =>
                  \A u, v \in Units : u # v => owner[u] # owner[v]
\* Every unit starts, and its player joins, whichever nodes come.
Starts == Starters # {} => <>(\A u \in Units : session[u] # None)
=============================================================================
