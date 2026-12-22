---------------------------- MODULE BoardedSave ----------------------------
EXTENDS Integers
CONSTANTS SaveOnBoarding, \* the first report aboard brings the body's own save
          LoadMissing,    \* a join loads that save when the unit went on without the body
          WaitReport      \* only after the unit's new owner reported its bodies

\* A player with a body alone boards a unit; the node dies at any moment. Items only grow.
VARIABLES
    items,   \* what the body carries
    boarded, \* what it carried when the Registry's row first said aboard, 0 before
    own,     \* the Registry's save of the body: the items in it
    unit,    \* the unit's save: the items of the body in it, -1 without the body
    phase,   \* "alive", "lost" (node dead), "resumed" (the unit runs elsewhere), "reported"
    copies,  \* living bodies after the loss
    joined   \* "no", "alive", "dead"
vars == <<items, boarded, own, unit, phase, copies, joined>>

Init == /\ items = 1 /\ boarded = 0 /\ own = 1 /\ unit = -1
        /\ phase = "alive" /\ copies = 0 /\ joined = "no"

Collect == /\ phase = "alive" /\ items < 3 /\ items' = items + 1
           /\ UNCHANGED <<boarded, own, unit, phase, copies, joined>>
Board == /\ phase = "alive" /\ boarded = 0 /\ boarded' = items
         /\ own' = IF SaveOnBoarding THEN items ELSE own
         /\ UNCHANGED <<items, unit, phase, copies, joined>>
SaveUnit == /\ phase = "alive" /\ boarded # 0 /\ unit' = items
            /\ UNCHANGED <<items, boarded, own, phase, copies, joined>>
Kill == /\ phase = "alive" /\ boarded # 0 /\ phase' = "lost"
        /\ UNCHANGED <<items, boarded, own, unit, copies, joined>>
Resume == /\ phase = "lost" /\ phase' = "resumed"
          /\ copies' = copies + (IF unit = -1 THEN 0 ELSE 1)
          /\ UNCHANGED <<items, boarded, own, unit, joined>>
OwnerReports == /\ phase = "resumed" /\ phase' = "reported"
                /\ UNCHANGED <<items, boarded, own, unit, copies, joined>>
Join == /\ joined = "no"
        /\ IF ~LoadMissing
           THEN /\ phase \in {"resumed", "reported"}
                /\ joined' = IF unit = -1 THEN "dead" ELSE "alive"
                /\ items' = unit /\ UNCHANGED copies
           ELSE /\ phase \in IF WaitReport THEN {"reported"} ELSE {"lost", "resumed", "reported"}
                /\ joined' = "alive"
                /\ IF phase = "reported" /\ unit # -1
                   THEN items' = unit /\ UNCHANGED copies
                   ELSE items' = own /\ copies' = copies + 1
        /\ UNCHANGED <<boarded, own, unit, phase>>

Next == Collect \/ Board \/ SaveUnit \/ Kill \/ Resume \/ OwnerReports \/ Join
Spec == Init /\ [][Next]_vars /\ WF_vars(Resume) /\ WF_vars(OwnerReports) /\ WF_vars(Join)

Survives == joined # "dead"
OneBody == copies <= 1
\* Nothing the body carried when it boarded is lost.
ItemsKept == joined = "alive" => items >= boarded
Joins == phase = "lost" ~> joined # "no"
=============================================================================
