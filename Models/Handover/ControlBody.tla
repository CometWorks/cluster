----------------------------- MODULE ControlBody -----------------------------
EXTENDS Naturals
CONSTANT MaxTarget, BodyRoutes
VARIABLES phase, size, target, body
vars == <<phase, size, target, body>>

Init == /\ phase = "imported"
        /\ size \in {0, 1, MaxTarget, MaxTarget + 1}
        /\ target = 0 /\ body = 0

\* One unit for the route, client ID and fence. An escaped view can expand threefold.
Send(route) ==
    /\ phase' = route /\ UNCHANGED size
    /\ IF route \in BodyRoutes
          THEN /\ target' = 1 /\ body' = size
          ELSE /\ target' = 1 + 3 * size /\ body' = 0

Next == \/ /\ phase = "imported" /\ Send("ready")
        \/ /\ phase \in {"ready", "imported"} /\ Send("adopt")
        \/ /\ phase \in {"imported", "ready", "adopt"} /\ Send("restore-ready")
        \/ /\ phase = "restore-ready" /\ Send("restore")
        \/ /\ phase \in {"ready", "adopt", "restore"}
           /\ phase' = "done" /\ UNCHANGED <<target, body, size>>

Spec == Init /\ [][Next]_vars
Fits == target <= MaxTarget
Preserved == phase # "imported" => body = size
=============================================================================
