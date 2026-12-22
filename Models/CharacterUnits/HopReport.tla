------------------------------- MODULE HopReport -------------------------------
(* SE-2974: hops of one online body alone next to a unit. The Gateway goes  *)
(* by the Registry's row, which names the source of a finished hop until    *)
(* the target's next report arrives.                                        *)
EXTENDS Naturals
CONSTANTS AwaitReport,  \* TRUE: no hop is due before the target of the last one reported the body
          KeepRefused,  \* TRUE: a hop the source refuses leaves the session alone
          HoldEnds,     \* TRUE: the wait can run out before the target's report arrives
          MaxFlips      \* flips of the unit to the other node
VARIABLES body, unit, row, wire, last, moves, flips, reconnected, stale
vars == <<body, unit, row, wire, last, moves, flips, reconnected, stale>>

Nodes == {"a", "b"}
Other(n) == IF n = "a" THEN "b" ELSE "a"
NoReport == 100

\* moves counts the finished hops and stands in for the time of a report. The session is where the body is: a hop
\* switches it before it ends.
Init == /\ body = "a" /\ unit = "b"
        /\ row = [node |-> "a", at |-> 0]
        /\ wire = [n \in Nodes |-> NoReport]
        /\ last = "none"
        /\ moves = 0 /\ flips = 0 /\ reconnected = FALSE /\ stale = FALSE

\* The node holding the body samples a heartbeat. It replaces the one still on its way.
Sample == /\ wire' = [wire EXCEPT ![body] = moves]
          /\ UNCHANGED <<body, unit, row, last, moves, flips, reconnected, stale>>
\* The Registry takes it unless the row is newer.
Take(n) == /\ wire[n] # NoReport
           /\ row' = IF wire[n] >= row.at THEN [node |-> n, at |-> wire[n]] ELSE row
           /\ wire' = [wire EXCEPT ![n] = NoReport]
           /\ UNCHANGED <<body, unit, last, moves, flips, reconnected, stale>>

Awaited == last # "none" /\ (row.node # last \/ row.at < moves)
HoldOver == /\ HoldEnds /\ Awaited /\ last' = "none"
            /\ UNCHANGED <<body, unit, row, wire, moves, flips, reconnected, stale>>
Due == row.node # unit /\ ~(AwaitReport /\ Awaited)
Hop == /\ Due /\ row.node = body
       /\ body' = unit /\ last' = unit /\ moves' = moves + 1
       /\ UNCHANGED <<unit, row, wire, flips, reconnected, stale>>
\* The row's node doesn't hold the body: it answers 409.
Refuse == /\ Due /\ row.node # body
          /\ stale' = TRUE
          /\ reconnected' = (reconnected \/ ~KeepRefused)
          /\ UNCHANGED <<body, unit, row, wire, last, moves, flips>>
Flip == /\ flips < MaxFlips /\ flips' = flips + 1 /\ unit' = Other(unit)
        /\ UNCHANGED <<body, row, wire, last, moves, reconnected, stale>>

Next == Sample \/ (\E n \in Nodes : Take(n)) \/ HoldOver \/ Hop \/ Refuse \/ Flip
Spec == Init /\ [][Next]_vars
        /\ WF_vars(Sample) /\ (\A n \in Nodes : WF_vars(Take(n))) /\ WF_vars(Hop)

NoReconnect == ~reconnected
NoStaleHop == ~stale
\* The wait never keeps a body away from the unit for good.
Settles == <>[](body = unit)
=============================================================================
