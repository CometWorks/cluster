---------------------------- MODULE ManagedHosts ---------------------------
EXTENDS Naturals
CONSTANT UseSlot
VARIABLES registered, cut, fenced, promoted
vars == <<registered, cut, fenced, promoted>>
Slots == {"home", "far"}
Init == /\ registered = [s \in {} |-> "machine"] /\ cut = FALSE /\ fenced = FALSE /\ promoted = FALSE
Join ==
    /\ DOMAIN registered = {}
    /\ registered' = [s \in Slots |-> IF UseSlot THEN s ELSE "machine"]
    /\ UNCHANGED <<cut, fenced, promoted>>
Lapse ==
    /\ DOMAIN registered # {}
    /\ cut' = TRUE
    /\ fenced' = (registered["far"] # "far")
    /\ promoted' = (fenced' /\ registered["home"] = registered["far"])
    /\ UNCHANGED registered
Spec == Init /\ [][Join \/ Lapse]_vars
LocalHold == cut => ~fenced /\ ~promoted
=============================================================================
