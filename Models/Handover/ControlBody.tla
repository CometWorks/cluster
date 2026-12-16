----------------------------- MODULE ControlBody -----------------------------
EXTENDS Naturals
CONSTANT MaxTarget, BodyRoutes, WorkerRoutes
VARIABLES phase, size, target, body, remaining
vars == <<phase, size, target, body, remaining>>

Init == /\ phase = "imported"
        /\ size \in {0, 1, MaxTarget, MaxTarget + 1}
        /\ target = 0 /\ body = 0 /\ remaining = 0

\* One unit for the route, client ID and fence. An escaped view can expand threefold.
Send(route) ==
    /\ phase' = route /\ UNCHANGED size
    /\ IF route \in BodyRoutes
          THEN /\ target' = 1 /\ body' = size
          ELSE /\ target' = 1 + 3 * size /\ body' = 0
    /\ remaining' = body'

Next == \/ /\ remaining > 0
           /\ remaining' = remaining - 1
           /\ UNCHANGED <<phase, size, target, body>>
        \/ /\ remaining = 0
           /\ \/ /\ phase = "imported" /\ Send("ready")
              \/ /\ phase \in {"ready", "imported"} /\ Send("adopt")
              \/ /\ phase \in {"imported", "ready", "adopt"} /\ Send("restore-ready")
              \/ /\ phase = "restore-ready" /\ Send("restore")
              \/ /\ phase \in {"ready", "adopt", "restore"}
                 /\ phase' = "done" /\ UNCHANGED <<target, body, size, remaining>>

Spec == Init /\ [][Next]_vars
Fits == target <= MaxTarget
Preserved == phase # "imported" => body = size
ListenerAvailable == remaining = 0 \/ phase \in WorkerRoutes
=============================================================================
