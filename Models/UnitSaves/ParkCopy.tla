------------------------------ MODULE ParkCopy ------------------------------
(* SE-2940: a unit parks while a player controls a body standing on it. The *)
(* body stays live on the node. When the unit loads elsewhere after the     *)
(* player's logoff, the Registry's duplicate guard keeps the copy aboard.   *)
EXTENDS Naturals
CONSTANT ParkControlled \* TRUE: the parked state holds the controlled body too
VARIABLES unit, online, version, live, saved, copy
vars == <<unit, online, version, live, saved, copy>>
None == 9

Init == /\ unit = "live" /\ online = TRUE /\ version = 0 /\ live = 0
        /\ saved = None /\ copy = None
Periodic == /\ unit = "live" /\ saved' = version
            /\ UNCHANGED <<unit, online, version, live, copy>>
Park == /\ unit = "live" /\ unit' = "offline"
        /\ saved' = IF ParkControlled THEN version ELSE None
        /\ UNCHANGED <<online, version, live, copy>>
Change == /\ online /\ version < 2 /\ version' = version + 1 /\ live' = version'
          /\ UNCHANGED <<unit, online, saved, copy>>
Logoff == /\ online /\ unit # "live" /\ online' = FALSE
          /\ UNCHANGED <<unit, version, live, saved, copy>>
Load == /\ unit = "offline" /\ unit' = "loaded" /\ copy' = saved
        /\ UNCHANGED <<online, version, live, saved>>
Guard == /\ live # None /\ copy # None
         /\ IF online THEN copy' = None /\ live' = live ELSE live' = None /\ copy' = copy
         /\ UNCHANGED <<unit, online, version, saved>>

Next == Periodic \/ Park \/ Change \/ Logoff \/ Load \/ Guard
Spec == Init /\ [][Next]_vars
NewestSurvives == live = version \/ copy = version
=============================================================================
