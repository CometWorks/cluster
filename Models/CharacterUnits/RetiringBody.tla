---------------------------- MODULE RetiringBody ----------------------------
(* SE-3095: node A retires with a logged-off player's body aboard a unit.  *)
(* A unloads the unit, B loads it later, and the Registry's row of the     *)
(* body keeps naming A until B reports the player.                         *)
CONSTANTS CountWithUnit, \* TRUE: a row aboard a unit that left A does not hold A
          WaitSampled,   \* TRUE: but only once A sampled its bodies after the unit left
          SessionByUnit  \* TRUE: a session belongs on the node of the unit its body is aboard
VARIABLES unit, body, row, aboard, sampled, open, session, ready, reconnected
vars == <<unit, body, row, aboard, sampled, open, session, ready, reconnected>>

\* unit: "A", "offline" or "B". body: "unit" (aboard, or in the unit's save), "A" or "B" (alone there) or
\* "none" (removed). row: the node the Registry's row names, or "dead"; aboard: the row names the unit as well.
TypeOK == /\ unit \in {"A", "offline", "B"} /\ body \in {"unit", "A", "B", "none"}
          /\ row \in {"A", "B", "dead"} /\ session \in {"none", "A", "B"}
          /\ {aboard, sampled, open, ready, reconnected} \subseteq BOOLEAN

Init == /\ unit = "A" /\ body = "unit" /\ row = "A" /\ aboard = TRUE /\ sampled = FALSE
        /\ open = TRUE /\ session = "none" /\ ready = FALSE /\ reconnected = FALSE

\* The body goes into the unit's save, or stays behind.
Unload == /\ unit = "A" /\ unit' = "offline"
          /\ body' \in IF body = "unit" THEN {"unit", "A"} ELSE {body}
          /\ UNCHANGED <<row, aboard, sampled, open, session, ready, reconnected>>
\* A plugin removes the body of a player who is away. Its node reports that (SE-3100), or stopped before it could.
Remove == /\ session = "none" /\ body = "unit" /\ unit # "offline" /\ body' = "none"
          /\ UNCHANGED <<unit, row, aboard, sampled, open, session, ready, reconnected>>
ReportRemoved == /\ body = "none" /\ row # "dead" /\ row' = "dead" /\ aboard' = FALSE
                 /\ UNCHANGED <<unit, body, sampled, open, session, ready, reconnected>>
\* A's heartbeat with its bodies: it reports a body it holds alone.
SampleA == /\ open /\ unit # "A" /\ ~sampled /\ sampled' = TRUE
           /\ aboard' = IF body = "A" /\ row = "A" THEN FALSE ELSE aboard
           /\ UNCHANGED <<unit, body, row, open, session, ready, reconnected>>
\* The drain sends a body alone to the receiver, once the row says it is alone.
Send == /\ open /\ row = "A" /\ ~aboard /\ body = "A" /\ session = "none"
        /\ body' = "B" /\ row' = "B"
        /\ UNCHANGED <<unit, aboard, sampled, open, session, ready, reconnected>>
\* Placement, or a join that waits for the unit.
Load == /\ unit = "offline" /\ unit' = "B"
        /\ UNCHANGED <<body, row, aboard, sampled, open, session, ready, reconnected>>
\* B reports a body it holds at once, a player without one only when its client has loaded the world.
ReportB == /\ \/ /\ unit = "B" /\ body = "unit" /\ row' = "B" /\ aboard' = TRUE
              \/ /\ session = "B" /\ ready /\ body = "none" /\ row' = "dead" /\ aboard' = FALSE
           /\ UNCHANGED <<unit, body, sampled, open, session, ready, reconnected>>

\* The join of a body aboard waits for the unit and goes to its node.
Join == /\ session = "none" /\ row # "dead"
        /\ IF aboard THEN unit = "B" /\ session' = "B" ELSE row = "B" /\ session' = "B"
        /\ UNCHANGED <<unit, body, row, aboard, sampled, open, ready, reconnected>>
Ready == /\ session # "none" /\ ~ready /\ ready' = TRUE
         /\ UNCHANGED <<unit, body, row, aboard, sampled, open, session, reconnected>>
\* The away check. Its grace is longer than a node takes to report a body it holds, and shorter than some clients
\* take to load the world. A reconnect to the node that holds the body is right; one to a node without it is not.
Belongs == IF SessionByUnit /\ aboard /\ unit = "B" THEN "B" ELSE row
Reconnect == /\ session # "none" /\ row # "dead" /\ Belongs # session
             /\ ~(unit = "B" /\ body = "unit") /\ ~(ready /\ body = "none")
             /\ reconnected' = (reconnected \/ body # Belongs)
             /\ session' = "none" /\ ready' = FALSE
             /\ UNCHANGED <<unit, body, row, aboard, sampled, open>>

Working == unit = "A" \/ (row = "A" /\ ~(CountWithUnit /\ aboard /\ (WaitSampled => sampled)))
Close == /\ open /\ ~Working /\ open' = FALSE
         /\ UNCHANGED <<unit, body, row, aboard, sampled, session, ready, reconnected>>

Next == Unload \/ Remove \/ ReportRemoved \/ SampleA \/ Send \/ Load \/ ReportB \/ Join \/ Ready \/ Reconnect \/ Close
\* No fairness for Load, Join and Remove: the player may not come back. None for ReportRemoved: the report may be lost.
Spec == Init /\ [][Next]_vars
        /\ WF_vars(Unload) /\ WF_vars(SampleA) /\ WF_vars(Send) /\ WF_vars(ReportB) /\ WF_vars(Reconnect)
        /\ WF_vars(Close)

\* A closes without the drain's patience.
Closes == <>(~open)
ClosesEmpty == ~open => unit # "A" /\ body # "A"
NoNeedlessReconnect == ~reconnected
=============================================================================
