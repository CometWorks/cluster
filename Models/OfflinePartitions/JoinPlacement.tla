--------------------------- MODULE JoinPlacement ---------------------------
EXTENDS Naturals, FiniteSets

\* The undirected join case of Demand, with several rows sharing one host.
\* A row moves from request to ownership to the node's report. A report
\* replaces the estimate. The same row must never cost two reservations.
CONSTANTS Nodes, Rows
Cost == <<1, 4, 0>>
Clients == <<1, 1, 2>>
VARIABLES request, owner, reported
vars == <<request, owner, reported>>
None == "none"
Init == /\ request = [r \in Rows |-> None]
        /\ owner = [r \in Rows |-> None]
        /\ reported = {}

RECURSIVE Total(_, _)
Total(rs, f) ==
    IF rs = {} THEN 0
    ELSE LET r == CHOOSE r \in rs : TRUE IN f[r] + Total(rs \ {r}, f)

\* Costs include the client floor. The model fixes the estimate and
\* the subsequent measurement to the same value to expose lost charges.
Work == [r \in Rows |-> IF Cost[r] >= Clients[r] THEN Cost[r] ELSE Clients[r]]
Held(n) == {r \in Rows : owner[r] = n}
Pending(n) == {r \in Rows : request[r] = n /\ owner[r] = None}
Charge(n) == Total(Held(n) \cap reported, Work)
             + Total((Held(n) \ reported) \cup Pending(n), Work)
Count(n) == Cardinality(Held(n) \cup Pending(n))
Preferred(n, m) ==
    \/ Charge(n) < Charge(m)
    \/ /\ Charge(n) = Charge(m)
       /\ Count(n) <= Count(m)
Join(r, n) ==
    /\ owner[r] = None
    /\ IF request[r] = None THEN \A m \in Nodes : Preferred(n,m)
       ELSE request[r] = n
    /\ request' = [request EXCEPT ![r] = n]
    /\ UNCHANGED <<owner, reported>>
Claim(r) ==
    /\ request[r] # None /\ owner[r] = None
    /\ owner' = [owner EXCEPT ![r] = request[r]]
    /\ UNCHANGED <<request, reported>>
Report(r) ==
    /\ owner[r] # None
    /\ reported' = reported \cup {r}
    /\ request' = [request EXCEPT ![r] = None]
    /\ UNCHANGED owner
Expire(r) ==
    /\ owner[r] = None
    /\ request' = [request EXCEPT ![r] = None]
    /\ UNCHANGED <<owner, reported>>
Next == \E r \in Rows : (\E n \in Nodes : Join(r,n)) \/ Claim(r) \/ Report(r) \/ Expire(r)
Spec == Init /\ [][Next]_vars
ChargedOnce == \A n \in Nodes :
    Charge(n) = Total({r \in Rows : request[r] = n \/ owner[r] = n}, Work)
============================================================================
