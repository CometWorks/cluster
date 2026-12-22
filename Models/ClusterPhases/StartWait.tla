--------------------------- MODULE StartWait ---------------------------
\* SE-3008: where a unit that was loaded at the stop starts after a restart, and where its player joins.
EXTENDS Naturals
CONSTANTS Nodes,    \* the regular node slots
          Home,     \* those in the unit's region
          Spares,   \* the hot spares
          Starters, \* the slots whose node registers in this start; the rest stay down
          Wait      \* TRUE (SE-3008): the unit waits for a regular node of its region until the deadline
VARIABLES up, expired, owner, late, session
vars == <<up, expired, owner, late, session>>
None == "none"

\* A new Registry process: no node of the old run is left, the unit's row names a lost owner, and the player
\* who was aboard is logged off.
Init == up = {} /\ expired = FALSE /\ owner = None /\ late = FALSE /\ session = None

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
\* ReconcileUnits, ReassignTarget: the sweep gives the unit to a node. With Wait, only to a regular node of its
\* region until the deadline.
Reassign(n) == /\ owner = None /\ n \in Ordered
               /\ Wait /\ ~expired => n \in Preferred
               /\ owner' = n /\ late' = expired
               /\ UNCHANGED <<up, expired, session>>

\* ResolveCharacterRoute: a body aboard a unit joins the unit's owner; without one the join is held.
Join == /\ session = None /\ owner # None
        /\ session' = owner
        /\ UNCHANGED <<up, expired, owner, late>>

Next == (\E n \in Nodes : Register(n) \/ Reassign(n)) \/ Expire \/ Join

Spec == Init /\ [][Next]_vars
        /\ WF_vars(Expire) /\ WF_vars(Join)
        /\ (\A n \in Nodes : WF_vars(Register(n)))
        /\ WF_vars(\E n \in Nodes : Reassign(n))

TypeOK == /\ up \subseteq Starters /\ expired \in BOOLEAN /\ late \in BOOLEAN
          /\ owner \in Nodes \cup {None} /\ session \in Nodes \cup {None}

\* Before the deadline the unit starts on a regular node of its region only.
StartsInRegion == owner # None => (owner \in Home \ Spares \/ late)
\* A player is on a hot spare only by the fallback after the deadline.
NotOnSpare == session \in Spares => late
\* The unit starts, and its player joins, whichever nodes come.
Starts == Starters # {} => <>(session # None)
=============================================================================
