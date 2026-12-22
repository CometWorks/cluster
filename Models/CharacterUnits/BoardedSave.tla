---------------------------- MODULE BoardedSave ----------------------------
EXTENDS Integers
CONSTANTS SaveOnBoarding, \* the first report aboard brings the body's own save
          LoadMissing,    \* a join loads that save when the unit went on without the body
          WaitReport,     \* only after a sample of its bodies the unit's new owner took once it had built the unit
          DropOwn         \* a unit save with the body in it replaces the body's own save

\* A player with a body alone boards a unit; the node dies at any moment. Items only grow until the unit has a save with
\* the body in it. From then on the player can also stow one of them aboard.
VARIABLES
    items,   \* what the body carries
    boarded, \* what it carried when the Registry's row first said aboard, 0 before
    own,     \* the Registry's save of the body: the items in it
    unit,    \* the unit's save: the items of the body in it, -1 without the body
    phase,   \* "alive", "lost" (node dead), "resumed" (the unit runs elsewhere), "reported"
    copies,  \* living bodies after the loss
    joined,  \* "no", "alive", "dead"
    stowed,  \* items put into a container of the unit
    left     \* the unit went on from a state without the body
vars == <<items, boarded, own, unit, phase, copies, joined, stowed, left>>

Init == /\ items = 1 /\ boarded = 0 /\ own = 1 /\ unit = -1
        /\ phase = "alive" /\ copies = 0 /\ joined = "no" /\ stowed = 0 /\ left = TRUE

Collect == /\ phase = "alive" /\ items < 3 /\ stowed = 0 /\ items' = items + 1
           /\ UNCHANGED <<boarded, own, unit, phase, copies, joined, stowed, left>>
Stow == /\ phase = "alive" /\ unit > 0 /\ stowed = 0 /\ stowed' = 1 /\ items' = items - 1
        /\ UNCHANGED <<boarded, own, unit, phase, copies, joined, left>>
Board == /\ phase = "alive" /\ boarded = 0 /\ boarded' = items
         /\ own' = IF SaveOnBoarding THEN items ELSE own
         /\ UNCHANGED <<items, unit, phase, copies, joined, stowed, left>>
SaveUnit == /\ phase = "alive" /\ boarded # 0 /\ unit' = items
            /\ own' = IF DropOwn THEN 0 ELSE own
            /\ UNCHANGED <<items, boarded, phase, copies, joined, stowed, left>>
Kill == /\ phase = "alive" /\ boarded # 0 /\ phase' = "lost"
        /\ UNCHANGED <<items, boarded, own, unit, copies, joined, stowed, left>>
\* From its save, or from a flip's state or shadow, which has a pilot the save lacks and no standing body.
Resume == /\ phase = "lost" /\ phase' = "resumed"
          /\ left' \in BOOLEAN
          /\ copies' = copies + (IF left' THEN 0 ELSE 1)
          /\ UNCHANGED <<items, boarded, own, unit, joined, stowed>>
OwnerReports == /\ phase = "resumed" /\ phase' = "reported"
                /\ UNCHANGED <<items, boarded, own, unit, copies, joined, stowed, left>>
\* What a body that came back with the unit has.
Aboard == IF unit = -1 THEN items ELSE unit
Join == /\ joined = "no"
        /\ IF ~LoadMissing \/ own = 0
           THEN /\ phase \in {"resumed", "reported"}
                /\ joined' = IF left THEN "dead" ELSE "alive"
                /\ items' = Aboard /\ UNCHANGED copies
           ELSE /\ phase \in IF WaitReport THEN {"reported"} ELSE {"lost", "resumed", "reported"}
                /\ joined' = "alive"
                /\ IF phase = "reported" /\ ~left
                   THEN items' = Aboard /\ UNCHANGED copies
                   ELSE items' = own /\ copies' = copies + 1
        /\ UNCHANGED <<boarded, own, unit, phase, stowed, left>>

Next == Collect \/ Stow \/ Board \/ SaveUnit \/ Kill \/ Resume \/ OwnerReports \/ Join
Spec == Init /\ [][Next]_vars /\ WF_vars(Resume) /\ WF_vars(OwnerReports) /\ WF_vars(Join)

\* A body in no save of the unit comes back from its own. Once the unit's save had it, the unit coming back from
\* another state without it is a death, as before SE-2982.
Survives == joined = "dead" => unit # -1
OneBody == copies <= 1
\* Nothing the body carried when it boarded is lost.
ItemsKept == joined = "alive" => items >= boarded \/ unit # -1
\* The items stowed aboard, which any newer state of the unit has, are not in the body as well.
NothingTwice == joined = "alive" /\ left /\ stowed = 1 => unit = -1
Joins == phase = "lost" ~> joined # "no"
=============================================================================
