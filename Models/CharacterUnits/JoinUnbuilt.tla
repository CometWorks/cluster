------------------------------ MODULE JoinUnbuilt ------------------------------
(***************************************************************************)
(* The join of a player whose living body is aboard a unit that has an    *)
(* owner but isn't built there yet (SE-2849). CharacterUnits gives a      *)
(* unit to its next owner and builds it in one step; here the two are     *)
(* apart. A node that takes over hundreds of units owns them long before  *)
(* it has built them, and a player let in before that got the respawn     *)
(* screen while its body was still to come with the ship.                 *)
(*                                                                         *)
(* The Registry knows that the unit is there from the owner's first       *)
(* report of a place of it, and that its body is known from the owner's   *)
(* next sample of the bodies. It keeps both in memory only. One player,   *)
(* one unit. README.md maps the actions to the code.                      *)
(***************************************************************************)
EXTENDS Naturals

CONSTANTS
    Nodes,          \* nodes
    First,          \* the unit's owner at the start
    MaxMoves,       \* times the unit gets another owner, is unloaded or loses its node
    MaxRestarts,    \* Gateway restarts
    WaitBuilt,      \* TRUE: a join waits until the owner has built the unit and sampled its bodies
    WaitEnds        \* TRUE: it waits character.joinBuildSeconds at most

ASSUME First \in Nodes /\ MaxMoves \in Nat /\ MaxRestarts \in Nat /\ {WaitBuilt, WaitEnds} \subseteq BOOLEAN

VARIABLES
    owner,      \* the unit's owner, "offline" without one
    built,      \* the owner has built the unit, with the body in it
    place,      \* the Registry has heard a place of the unit from this owner
    sample,     \* and a sample of the owner's bodies since
    online,     \* the player is on the owner's node
    waited,     \* the join has waited as long as it may (for a player online: had, when it got in)
    screen,     \* the player got the respawn screen
    moves, restarts

vars == <<owner, built, place, sample, online, waited, screen, moves, restarts>>

Init ==
    /\ owner = First /\ built = TRUE /\ place = TRUE /\ sample = TRUE
    /\ online = FALSE /\ waited = FALSE /\ screen = FALSE
    /\ moves = 0 /\ restarts = 0

\* Another owner at a new epoch: nothing the Registry knew of the unit holds for it, and the wait starts again.
NewOwner(n) ==
    /\ owner' = n
    /\ built' = FALSE /\ place' = FALSE /\ sample' = FALSE /\ waited' = FALSE

\* The owner is lost, with the player on it, and the Registry gives the unit to a live node; or, while the player is
\* away, the unit flips. (A flip with the player online is CharacterUnits'.)
Move(n) ==
    /\ moves < MaxMoves /\ owner # "offline" /\ n # owner
    /\ NewOwner(n)
    /\ online' = FALSE
    /\ moves' = moves + 1
    /\ UNCHANGED <<screen, restarts>>

Unload ==
    /\ moves < MaxMoves /\ owner # "offline" /\ built /\ ~online
    /\ NewOwner("offline")
    /\ moves' = moves + 1
    /\ UNCHANGED <<online, screen, restarts>>

\* The join loads an offline unit.
Load(n) ==
    /\ owner = "offline" /\ ~online
    /\ NewOwner(n)
    /\ UNCHANGED <<online, screen, moves, restarts>>

\* Not fair: a unit at an asteroid whose base is broken isn't built.
Build ==
    /\ owner # "offline" /\ ~built
    /\ built' = TRUE
    /\ UNCHANGED <<owner, place, sample, online, waited, screen, moves, restarts>>

ReportPlace ==
    /\ built /\ ~place
    /\ place' = TRUE
    /\ UNCHANGED <<owner, built, sample, online, waited, screen, moves, restarts>>

Sample ==
    /\ place /\ ~sample
    /\ sample' = TRUE
    /\ UNCHANGED <<owner, built, place, online, waited, screen, moves, restarts>>

\* A join that waits starts over. A player who got in after the whole wait stays one.
GatewayRestart ==
    /\ restarts < MaxRestarts
    /\ place' = FALSE /\ sample' = FALSE /\ waited' = (online /\ waited)
    /\ restarts' = restarts + 1
    /\ UNCHANGED <<owner, built, online, screen, moves>>

BeingBuilt == ~(place /\ sample)

WaitOver ==
    /\ WaitEnds /\ ~online /\ owner # "offline" /\ BeingBuilt /\ ~waited
    /\ waited' = TRUE
    /\ UNCHANGED <<owner, built, place, sample, online, screen, moves, restarts>>

Join ==
    /\ ~online /\ owner # "offline"
    /\ WaitBuilt /\ BeingBuilt => waited
    /\ online' = TRUE
    /\ UNCHANGED <<owner, built, place, sample, waited, screen, moves, restarts>>

\* The node has no body for the player.
Bodyless ==
    /\ online /\ ~built /\ ~screen
    /\ screen' = TRUE
    /\ UNCHANGED <<owner, built, place, sample, online, waited, moves, restarts>>

Next ==
    \/ \E n \in Nodes : Move(n) \/ Load(n)
    \/ Unload \/ Build \/ ReportPlace \/ Sample \/ GatewayRestart \/ WaitOver \/ Join \/ Bodyless

Fairness ==
    /\ WF_vars(\E n \in Nodes : Load(n)) /\ WF_vars(ReportPlace) /\ WF_vars(Sample) /\ WF_vars(WaitOver)
    /\ WF_vars(Join)

Spec == Init /\ [][Next]_vars /\ Fairness

--------------------------------------------------------------------------
TypeOK ==
    /\ owner \in Nodes \cup {"offline"}
    /\ {built, place, sample, online, waited, screen} \subseteq BOOLEAN
    /\ sample => place
    /\ place => built

\* The player gets the respawn screen only where the ship didn't come in time.
NoEarlyScreen == [][screen' /\ ~screen => waited]_vars

\* And the player gets in, also when the ship never comes.
JoinEnds == <>[]online
=============================================================================
