--------------------------- MODULE OfflineCleanup ---------------------------
(***************************************************************************)
(* The removal of offline encounter units (SE-2130) on top of GhostFlip:   *)
(* the Registry ends the row of a unit while it is offline. The unit may   *)
(* have been unloaded a moment ago, with the owner still holding its       *)
(* parked copy because the answer to its offer is on the wire or lost, and *)
(* a player may call it up at the same moment.                             *)
(*                                                                         *)
(* README.md in this folder, section "OfflineCleanup", maps it to the code. *)
(***************************************************************************)
EXTENDS GhostFlip

CONSTANTS
    AtOnce,     \* TRUE: the pick and the end of the row are one step under the Registry's lock.
                \* FALSE: the unit is picked first and ended later, without another look.
    LetGoFirst  \* TRUE: a unit whose last owner has not handled the decision yet stays.

VARIABLE clean  \* "no", "picked" (only without AtOnce) or "gone": the row ended

cvars == <<vars, clean>>

\* A live node still holds the unit's grids or its parked copy.
Holds(n) == alive[n] /\ role[n] \in {"sim", "stopped", "parked"}

MayGo ==
    /\ reg.owner = Offline
    /\ LetGoFirst => ~\E n \in Nodes : Holds(n) /\ n \notin reg.lost

Pick == ~AtOnce /\ clean = "no" /\ MayGo /\ clean' = "picked" /\ UNCHANGED vars

Remove ==
    /\ \/ AtOnce /\ clean = "no" /\ MayGo
       \/ clean = "picked"
    /\ clean' = "gone"
    /\ UNCHANGED vars

\* Without a row the Registry changes nothing about the unit any more. Messages already sent still arrive.
CleanNext ==
    \/ Next /\ UNCHANGED clean /\ (clean = "gone" => UNCHANGED reg)
    \/ Pick
    \/ Remove

CleanSpec == Init /\ clean = "no" /\ [][CleanNext]_cvars

\* C1. A removed unit is simulated by no node, and none holds a copy it would wait with for an answer.
GoneIsGone == clean = "gone" => ~\E n \in Nodes : Holds(n) /\ n \notin reg.lost
=============================================================================
