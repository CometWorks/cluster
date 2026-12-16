----------------------------- MODULE ControlBody -----------------------------
\* Routing choices only. Worker scheduling and the ordering of commit and discard are outside this model.
EXTENDS Naturals
CONSTANT MaxTarget, BodyRoutes, WorkerRoutes
VARIABLES phase, size, target, body
vars == <<phase, size, target, body>>

Init == /\ phase \in {"imported", "unfenced"}
        /\ size \in {0, 1, MaxTarget, MaxTarget + 1}
        /\ target = 0 /\ body = 0

\* One unit for the route, client ID and fence. An escaped view can expand threefold.
Send(route) ==
    /\ phase' = route /\ UNCHANGED size
    /\ IF route \in BodyRoutes
          THEN /\ target' = 1 /\ body' = size
          ELSE /\ target' = 1 + 3 * size /\ body' = 0

Next == \/ /\ phase = "unfenced" /\ Send("capture")
        \/ /\ phase = "capture" /\ Send("import")
        \/ /\ phase = "import" /\ Send("direct-adopt")
        \/ /\ phase = "imported" /\ Send("ready")
        \/ /\ phase \in {"ready", "imported"} /\ Send("adopt")
        \/ /\ phase \in {"imported", "ready", "adopt"} /\ Send("restore-ready")
        \/ /\ phase = "restore-ready" /\ Send("restore")

Spec == Init /\ [][Next]_vars
Fits == target <= MaxTarget
Preserved == phase \notin {"imported", "unfenced"} => body = size
WorkerForAdoption == phase \in {"direct-adopt", "ready", "adopt", "restore-ready", "restore"} => phase \in WorkerRoutes
=============================================================================
