--------------------------- MODULE JoinPlacement ---------------------------
EXTENDS Naturals, FiniteSets, TLC

\* Undirected joins after eligibility filtering. Units are 1,000 sim-us/s.
\* Row 1 has two possible waiting clients. Rows 2 and 3 use anonymous demand.
CONSTANTS Nodes, Rows, OmitOwnerGuard
ASSUME OmitOwnerGuard \in BOOLEAN
NodeSymmetry == Permutations(Nodes)
None == "none"
Clients == {"a", "b"}
Stored == <<30, 0, 60>>
Members == <<3, 19, 4>>
Measured == <<12, 42, 2>>
TTL == 2

VARIABLES request, remaining, owner, online, reported, waiting
vars == <<request, remaining, owner, online, reported, waiting>>
Init == /\ request = [r \in Rows |-> None]
        /\ remaining = [r \in Rows |-> 0]
        /\ owner = [r \in Rows |-> None]
        /\ online = {}
        /\ reported = {}
        /\ waiting = [c \in Clients |-> 0]

RECURSIVE Total(_, _)
Total(rs, f) ==
    IF rs = {} THEN 0
    ELSE LET r == CHOOSE r \in rs : TRUE IN f[r] + Total(rs \ {r}, f)

\* JoinCosts: a report can include a client who still has a waiting entry.
Waiting(r) == IF r = 1 THEN {c \in Clients : waiting[c] > 0} ELSE {}
Present(r) == IF r = 1 /\ r \in reported THEN {"a"} ELSE {}
ClientCount(r) ==
    LET count == Cardinality(Waiting(r) \cup Present(r))
    IN IF count = 0 /\ r \notin online THEN 1 ELSE count
Estimate(r) ==
    IF r \in reported THEN Measured[r]
    ELSE IF r \notin online /\ Stored[r] > 0 THEN Stored[r]
    ELSE Members[r]
Work == [r \in Rows |-> IF Estimate(r) >= 10 * ClientCount(r)
                        THEN Estimate(r) ELSE 10 * ClientCount(r)]

\* FreeOfflineTarget: the ownership and pending loops add independently.
\* Claim leaves the request in place, so dropping the owner guard counts twice.
Owned(n) == {r \in Rows : owner[r] = n}
Pending(n) == {r \in Rows : request[r] = n /\ remaining[r] > 0
                            /\ (OmitOwnerGuard \/ owner[r] = None)}
Charge(n) == Total(Owned(n), Work) + Total(Pending(n), Work)
Count(n) == Cardinality(Owned(n)) + Cardinality(Pending(n))
Preferred(n, m) ==
    \/ Charge(n) < Charge(m)
    \/ /\ Charge(n) = Charge(m)
       /\ Count(n) <= Count(m)

\* A retry refreshes the wait even when a claim is already loading.
NoteJoin(c) == waiting' = [waiting EXCEPT ![c] = TTL]
Join(r, n) ==
    /\ owner[r] = None
    /\ IF remaining[r] > 0 THEN request[r] = n
       ELSE \A m \in Nodes : Preferred(n,m)
    /\ request' = [request EXCEPT ![r] = n]
    /\ remaining' = [remaining EXCEPT ![r] = TTL]
    /\ IF r = 1 THEN \E c \in Clients : NoteJoin(c) ELSE UNCHANGED waiting
    /\ UNCHANGED <<owner, online, reported>>
Claim(r) ==
    /\ remaining[r] > 0 /\ owner[r] = None
    /\ owner' = [owner EXCEPT ![r] = request[r]]
    /\ UNCHANGED <<request, remaining, online, reported, waiting>>
Loading(r) == owner[r] # None /\ r \notin online
Poll(c) ==
    /\ Loading(1) /\ NoteJoin(c)
    /\ UNCHANGED <<request, remaining, owner, online, reported>>
Fail(r) ==
    /\ Loading(r)
    /\ owner' = [owner EXCEPT ![r] = None]
    /\ UNCHANGED <<request, remaining, online, reported, waiting>>
\* A heartbeat removes the offline row and its stored cost before a report arrives.
Heartbeat(r) ==
    /\ Loading(r)
    /\ online' = online \cup {r}
    /\ request' = [request EXCEPT ![r] = None]
    /\ remaining' = [remaining EXCEPT ![r] = 0]
    /\ UNCHANGED <<owner, reported, waiting>>
Report(r) ==
    /\ r \in online /\ r \notin reported
    /\ reported' = reported \cup {r}
    /\ UNCHANGED <<request, remaining, owner, online, waiting>>
Dec(t) == IF t > 0 THEN t - 1 ELSE 0
Tick ==
    /\ remaining' = [r \in Rows |-> Dec(remaining[r])]
    /\ waiting' = [c \in Clients |-> Dec(waiting[c])]
    /\ UNCHANGED <<request, owner, online, reported>>
Next == \/ \E r \in Rows : (\E n \in Nodes : Join(r,n)) \/ Claim(r) \/ Fail(r)
                           \/ Heartbeat(r) \/ Report(r)
        \/ \E c \in Clients : Poll(c)
        \/ Tick
Spec == Init /\ [][Next]_vars

\* Independent oracle for this fixture. Assign one destination per row and
\* tabulate its price by phase, without using the selector's loops or Work.
Destination(r) ==
    IF owner[r] # None THEN owner[r] ELSE IF remaining[r] > 0 THEN request[r] ELSE None
FirstPrice ==
    IF 1 \notin online THEN 30
    ELSE IF 1 \in reported THEN (IF waiting["b"] > 0 THEN 20 ELSE 12)
    ELSE IF waiting["a"] > 0 /\ waiting["b"] > 0 THEN 20
    ELSE IF waiting["a"] > 0 \/ waiting["b"] > 0 THEN 10 ELSE 3
Price == <<FirstPrice, IF 2 \in reported THEN 42 ELSE 19,
           IF 3 \in reported THEN 2 ELSE IF 3 \in online THEN 4 ELSE 60>>
ChargedOnce == \A n \in Nodes :
    LET rows == {r \in Rows : Destination(r) = n}
    IN /\ Charge(n) = Total(rows, Price)
       /\ Count(n) = Cardinality(rows)
============================================================================
