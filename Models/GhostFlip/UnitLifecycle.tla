--------------------------- MODULE UnitLifecycle ---------------------------
(***************************************************************************)
(* Which unit each grid belongs to once every grid is a unit (SE-2939).    *)
(* GhostFlip.tla checks who simulates one unit; this module checks how the *)
(* set of units follows the grids: a node creates a unit for a new grid,   *)
(* merges the units whose grids dock (connector, merge block, landing      *)
(* gear, rotor or piston), splits off a unit for a grid group that comes   *)
(* apart, and ends the row of a unit whose last grid is gone. A flip, a    *)
(* node loss with the reassignment of its units, and the resume from the   *)
(* auto-save are kept, as single steps, because the regroup has to stay    *)
(* safe against them.                                                      *)
(*                                                                         *)
(* A unit's id is its root grid's id. A node keeps a label per grid it     *)
(* simulates: the unit the grid belongs to, 0 for a new grid without a     *)
(* unit yet. A connected component of a node's grids (physical group)      *)
(* belongs to the unit whose root is in it (the lowest such id when there  *)
(* are several: a merge), else to a new unit named after its lowest grid.  *)
(*                                                                         *)
(* README.md in this folder, section "UnitLifecycle", maps it to the code. *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Nodes,          \* nodes (model values)
    Grids,          \* grid ids (naturals): a unit's id is its root grid's id
    MaxOps,         \* docks and undocks (links and unlinks of components)
    MaxCloses,      \* grids closed (ground down, destroyed or deleted)
    MaxCrashes,     \* node processes lost
    MaxFlips,       \* flips
    MaxDrops,       \* SE-2943: a node loses a unit's grids without a close before it saved the unit (a defect:
                    \* dd0ecf0c's stale reconcile role closed a flip target's grids)
    AtomicRegroup,  \* TRUE: one Registry request creates, ends and saves every unit a regroup
                    \* touches. FALSE: the rows change at once, the saves follow with the next
                    \* auto-save of each unit.
    HeldGuard,      \* TRUE: a node resumes a unit it owns only if it did not already hold its
                    \* grids at this epoch. FALSE: whenever the unit's root grid is not here.
    HoldToEnd,      \* TRUE: a node ends only a unit whose grids it held at this epoch. FALSE: any
                    \* unit it owns that has no grids here.
    RestGroups,     \* TRUE: grids resting on each other (no lock) are one unit. FALSE: only docks.
    Hysteresis,     \* TRUE: grids of one unit within the leave gap stay together once they no
                    \* longer rest on each other. FALSE: they split as soon as the contact ends.
    EndGuard,       \* SE-2943: TRUE: the Registry refuses an end (no merge) of a unit the node never saved at
                    \* its epoch while a save exists, and takes the unit offline from that save. FALSE: it
                    \* ends the row whatever the node saved.
    CloseWitness,   \* SE-2994: TRUE: the node tells the Registry that the game closed every grid of an ended
                    \* unit (ground down, deleted, stored), and the end guard takes that end. FALSE: the guard
                    \* refuses it like a loss, and the closed grids come back from the old save.
    MaxReconciles,  \* SE-2965: reconciles queued (the game thread runs each one later)
    MaxLostAnswers, \* SE-3102: regroups the Registry takes whose answer never reaches the node (a timeout)
    ResendRegroup,  \* SE-3102: TRUE: the node sends that regroup again until it has the answer, and leaves its
                    \* units as they are meanwhile. FALSE: it plans a new one from what it holds then.
    StopGuard,      \* TRUE: the owner looks for grids docked to the unit, but not in it, once more when it stops
                    \* the unit. FALSE: only when it announces the stop, so one that docks after that stays.
    MaxUnloads,     \* units unloaded because nobody is near them, each loaded again later
    ParkGuard,      \* TRUE: the owner parks a unit for an unload only while every grid docked to it is in it.
                    \* FALSE: it parks the grids it counts, so one that docked since the last unit pass stays.
    ReconcileGuard  \* SE-2965: TRUE: the reconcile of a unit the node does not own closes the unit's root
                    \* grid only while the node counts that grid in the unit or in none. FALSE: whenever
                    \* the root grid is simulated here, also as a grid of the unit it was merged into.

ASSUME /\ Grids \subseteq Nat /\ 0 \notin Grids
       /\ {MaxOps, MaxCloses, MaxCrashes, MaxFlips, MaxDrops, MaxReconciles, MaxLostAnswers,
           MaxUnloads} \subseteq Nat
       /\ AtomicRegroup \in BOOLEAN /\ HeldGuard \in BOOLEAN /\ HoldToEnd \in BOOLEAN
       /\ RestGroups \in BOOLEAN /\ Hysteresis \in BOOLEAN /\ EndGuard \in BOOLEAN
       /\ ReconcileGuard \in BOOLEAN /\ CloseWitness \in BOOLEAN /\ ResendRegroup \in BOOLEAN
       /\ StopGuard \in BOOLEAN /\ ParkGuard \in BOOLEAN

None == "none"
Offline == "offline"   \* the owner of an unloaded unit: no node has it, its save waits for a load

VARIABLES
    alive,      \* node -> process is up
    world,      \* node -> its simulated grids as connected components (a set of sets of grids)
    rest,       \* node -> pairs of grids at rest in contact, within the join gap (a ship on a pad)
    close,      \* node -> pairs of grids within the leave gap; rest[n] \subseteq close[n]
    label,      \* node -> grid -> the unit the node counts the grid in, 0 without one
    view,       \* node -> unit -> the epoch the node owns the unit at, 0 when it does not
    held,       \* node -> unit -> the epoch at which the node last held the unit's grids
    owner,      \* unit -> the Registry's owner row: a node, or None (no row)
    ep,         \* unit -> the row's epoch
    next,       \* unit -> the next epoch; kept when a row ends, so a new row of that id is newer
    save,       \* unit -> the grids in the unit's newest auto-save (Registry, durable)
    granted,    \* unit -> the target of a pending grant, or None
    built,      \* grids built so far (a grid id is never used twice)
    dead,       \* grids closed and not rolled back by a crash
    saved,      \* grids that were in an auto-save at some time
    wrote,      \* unit -> <<node, epoch>> that wrote its newest save (UnitSave.Node, .Epoch), <<None, 0>> without
    lost,       \* SE-2994: node -> the units it holds that lost a grid here without a close by the game
    ops, closes, crashes, flips, drops,    \* budgets used
    queued,     \* SE-2965: node -> the units with a reconcile queued for the game thread
    recs,       \* reconciles queued so far (budget)
    out,        \* SE-3102: node -> the regroup the Registry took and the node still sends, or NoRegroup
    losses,     \* answers lost so far (budget)
    unloads     \* unloads so far (budget)

vars == <<alive, world, rest, close, label, view, held, owner, ep, next, save, granted, built, dead, saved,
          wrote, lost, ops, closes, crashes, flips, drops, queued, recs, out, losses, unloads>>

NoWrite == <<None, 0>>

\* A regroup still out: the unit of each grid in a unit it creates or changes (0 for the others), the epochs
\* of the units it creates (0 for the others) and the units it ends.
NoRegroup == [label |-> [g \in Grids |-> 0], made |-> [u \in Grids |-> 0], ended |-> {}]
\* The units it touches (GhostGrids.Regrouping): no save, flip or resume of them meanwhile.
OutUnits(n) == ({out[n].label[g] : g \in Grids} \cup out[n].ended) \ {0}

Min(S) == CHOOSE x \in S : \A y \in S : x <= y
Sim(n) == UNION world[n]
Comp(n, g) == CHOOSE C \in world[n] : g \in C
Owned(n) == {u \in Grids : view[n][u] # 0}
\* The units the node owns and has held the grids of at this epoch. Only these can end: a unit the
\* Registry gave the node (a node loss, a load) has no grids here until it is resumed.
Holding(n) == {u \in Owned(n) : held[n][u] = view[n][u]}
Labels(n, S) == {label[n][g] : g \in S} \ {0}
GridsOf(n, u) == {g \in Sim(n) : label[n][g] = u}

\* SE-2939 (Viktor): what holds a unit together: a dock (same component), a resting contact, and,
\* for grids already in one unit, being within the leave gap (hysteresis: no flapping when the
\* contact ends for a moment, and a unit loaded from its save stays whole).
Edge(n, a, b) ==
    \/ \E C \in world[n] : {a, b} \subseteq C
    \/ RestGroups /\ {a, b} \in rest[n]
    \/ Hysteresis /\ {a, b} \in close[n] /\ label[n][a] = label[n][b] /\ label[n][a] # 0
RECURSIVE Grow(_, _)
Grow(n, S) ==
    LET T == S \cup {b \in Sim(n) : \E a \in S : Edge(n, a, b)}
    IN IF T = S THEN S ELSE Grow(n, T)
\* The group of a grid: everything connected to it by those edges.
Group(n, g) == Grow(n, {g})

\* The unit a group belongs to: the lowest unit whose root grid is in it, else a new unit
\* named after its lowest grid.
Keeper(n, C) ==
    LET roots == {u \in Labels(n, C) : u \in C /\ label[n][u] = u}
    IN IF roots = {} THEN Min(C) ELSE Min(roots)

NewLabel(n) == [g \in Grids |-> IF g \in Sim(n) THEN Keeper(n, Group(n, g)) ELSE 0]

Init ==
    /\ alive = [n \in Nodes |-> TRUE]
    /\ world = [n \in Nodes |-> {}]
    /\ rest = [n \in Nodes |-> {}]
    /\ close = [n \in Nodes |-> {}]
    /\ label = [n \in Nodes |-> [g \in Grids |-> 0]]
    /\ view = [n \in Nodes |-> [u \in Grids |-> 0]]
    /\ held = [n \in Nodes |-> [u \in Grids |-> 0]]
    /\ owner = [u \in Grids |-> None]
    /\ ep = [u \in Grids |-> 0]
    /\ next = [u \in Grids |-> 1]
    /\ save = [u \in Grids |-> {}]
    /\ granted = [u \in Grids |-> None]
    /\ built = {}
    /\ dead = {}
    /\ saved = {}
    /\ wrote = [u \in Grids |-> NoWrite]
    /\ lost = [n \in Nodes |-> {}]
    /\ ops = 0 /\ closes = 0 /\ crashes = 0 /\ flips = 0 /\ drops = 0
    /\ queued = [n \in Nodes |-> {}]
    /\ recs = 0
    /\ out = [n \in Nodes |-> NoRegroup]
    /\ losses = 0
    /\ unloads = 0

-----------------------------------------------------------------------------
(* What happens to the grids on a node (the game) *)

\* A grid appears: built, pasted, a projection welded, spawned (NPC, encounter, drop container,
\* respawn pod), taken from ship storage. It has no unit yet.
Build(n, g) ==
    /\ alive[n]
    /\ g \notin built
    /\ built' = built \cup {g}
    /\ world' = [world EXCEPT ![n] = @ \cup {{g}}]
    /\ UNCHANGED <<alive, rest, close, label, view, held, owner, ep, next, save, granted, dead, saved, ops,
                   closes, crashes, flips, drops, wrote, lost>>

\* Two components dock.
Link(n) ==
    /\ alive[n]
    /\ ops < MaxOps
    /\ \E C1, C2 \in world[n] :
        /\ C1 # C2
        /\ world' = [world EXCEPT ![n] = (@ \ {C1, C2}) \cup {C1 \cup C2}]
    /\ ops' = ops + 1
    /\ UNCHANGED <<alive, rest, close, label, view, held, owner, ep, next, save, granted, built, dead, saved,
                   closes, crashes, flips, drops, wrote, lost>>

\* A component comes apart (undock, a merge block or rotor head detached, a grid split by damage).
Unlink(n) ==
    /\ alive[n]
    /\ ops < MaxOps
    /\ \E C \in world[n], P \in SUBSET Grids :
        /\ P # {} /\ P \subseteq C /\ P # C
        /\ world' = [world EXCEPT ![n] = (@ \ {C}) \cup {P, C \ P}]
    /\ ops' = ops + 1
    /\ UNCHANGED <<alive, rest, close, label, view, held, owner, ep, next, save, granted, built, dead, saved,
                   closes, crashes, flips, drops, wrote, lost>>

\* A grid is closed: ground down, destroyed, deleted by an admin or a cleaner.
Close(n, g) ==
    /\ alive[n]
    /\ closes < MaxCloses
    /\ g \in Sim(n)
    /\ world' = [world EXCEPT ![n] = {C \ {g} : C \in @} \ {{}}]
    /\ rest' = [rest EXCEPT ![n] = {p \in @ : g \notin p}]
    /\ close' = [close EXCEPT ![n] = {p \in @ : g \notin p}]
    /\ label' = [label EXCEPT ![n][g] = 0]
    /\ dead' = dead \cup {g}
    /\ closes' = closes + 1
    /\ UNCHANGED <<alive, view, held, owner, ep, next, save, granted, built, saved, ops, crashes,
                   flips, drops, wrote, lost>>

\* A grid comes to rest on another one it isn't docked to: a ship landed on a pad, no lock.
Land(n) ==
    /\ alive[n]
    /\ ops < MaxOps
    /\ \E a, b \in Sim(n) :
        /\ a # b
        /\ {a, b} \notin rest[n]
        /\ rest' = [rest EXCEPT ![n] = @ \cup {{a, b}}]
        /\ close' = [close EXCEPT ![n] = @ \cup {{a, b}}]
    /\ ops' = ops + 1
    /\ UNCHANGED <<alive, world, label, view, held, owner, ep, next, save, granted, built, dead,
                   saved, closes, crashes, flips, drops, wrote, lost>>

\* The contact ends but the grids are still near: the ship lifts off, a rover rolls on.
Lift(n) ==
    /\ alive[n]
    /\ ops < MaxOps
    /\ \E p \in rest[n] : rest' = [rest EXCEPT ![n] = @ \ {p}]
    /\ ops' = ops + 1
    /\ UNCHANGED <<alive, world, close, label, view, held, owner, ep, next, save, granted, built,
                   dead, saved, closes, crashes, flips, drops, wrote, lost>>

\* The grids are beyond the leave gap.
Depart(n) ==
    /\ alive[n]
    /\ ops < MaxOps
    /\ \E p \in close[n] \ rest[n] : close' = [close EXCEPT ![n] = @ \ {p}]
    /\ ops' = ops + 1
    /\ UNCHANGED <<alive, world, rest, label, view, held, owner, ep, next, save, granted, built,
                   dead, saved, closes, crashes, flips, drops, wrote, lost>>

-----------------------------------------------------------------------------
(* The node's unit pass and the Registry's regroup *)

\* SE-2943, the end guard: the ends of the node's pass the Registry refuses. An end that is no merge
\* (none of the unit's grids is left in the node's world, so no part names it in its From) of a
\* unit whose newest save another node or an older epoch wrote: the node never held a confirmed state
\* of it. SE-2994: unless the game closed every grid of the unit on the node (CloseWitness): the node
\* saw each close, so the unit lost none of them any other way, and that end is real.
EndBlocked(n) ==
    LET nl == NewLabel(n)
        old == Labels(n, Sim(n)) \cup (IF HoldToEnd THEN Holding(n) ELSE Owned(n))
        ended == old \ {nl[g] : g \in Sim(n)}
    IN {u \in ended : /\ EndGuard /\ GridsOf(n, u) = {} /\ wrote[u] # NoWrite /\ wrote[u] # <<n, ep[u]>>
                       /\ ~(CloseWitness /\ u \notin lost[n])}

\* The node brings its units in line with its components: one Registry request for every unit
\* whose grids change (merge, split, a new grid joins) or that has none left (ends), and every new
\* unit. The Registry takes it only from the owner of each changed unit at the row's epoch with
\* no grant pending, and only for new ids that have no row.
\* Regroup and AutoSave include the built-in timers in each saved version.
\* A regroup changes membership on the same node, not plugin ownership.
\* The Registry takes it whether or not its answer reaches the node; the node follows only an answer.
Take(n, answered) ==
    /\ alive[n]
    /\ out[n] = NoRegroup
    /\ LET nl == NewLabel(n)
           newU == {nl[g] : g \in Sim(n)}
           old == Labels(n, Sim(n)) \cup (IF HoldToEnd THEN Holding(n) ELSE Owned(n))
           ended == old \ newU
           created == newU \ old
           grids(u) == {g \in Sim(n) : nl[g] = u}
           changed == {u \in old \cap newU : grids(u) # GridsOf(n, u)}
           touched == changed \cup ended
       IN
        /\ touched \cup created # {}
        /\ EndBlocked(n) = {}
        /\ \A u \in touched : owner[u] = n /\ ep[u] = view[n][u] /\ granted[u] = None
        /\ \A u \in created : owner[u] = None
        /\ label' = IF answered THEN [label EXCEPT ![n] = nl] ELSE label
        /\ owner' = [u \in Grids |-> IF u \in ended THEN None
                                     ELSE IF u \in created THEN n ELSE owner[u]]
        /\ ep' = [u \in Grids |-> IF u \in created THEN next[u]
                                  ELSE IF u \in ended THEN 0 ELSE ep[u]]
        /\ next' = [u \in Grids |-> IF u \in created THEN next[u] + 1 ELSE next[u]]
        /\ view' = IF ~answered THEN view
                   ELSE [view EXCEPT ![n] = [u \in Grids |-> IF u \in created THEN next[u]
                                                              ELSE IF u \in ended THEN 0
                                                              ELSE view[n][u]]]
        /\ held' = IF ~answered THEN held
                   ELSE [held EXCEPT ![n] = [u \in Grids |-> IF u \in created THEN next[u]
                                                              ELSE held[n][u]]]
        /\ save' = [u \in Grids |->
                      IF u \in ended THEN {}
                      ELSE IF u \in created \cup changed
                           THEN IF AtomicRegroup THEN grids(u)
                                ELSE IF u \in created THEN {} ELSE save[u]
                      ELSE save[u]]
        /\ saved' = IF AtomicRegroup THEN saved \cup UNION {grids(u) : u \in created \cup changed}
                    ELSE saved
        /\ wrote' = [u \in Grids |->
                       IF u \in ended THEN NoWrite
                       ELSE IF u \in created \cup changed /\ AtomicRegroup
                            THEN <<n, IF u \in created THEN next[u] ELSE ep[u]>>
                       ELSE wrote[u]]
        /\ lost' = IF answered THEN [lost EXCEPT ![n] = @ \ ended] ELSE lost
        /\ ~answered =>
             out' = IF ~ResendRegroup THEN out
                    ELSE [out EXCEPT ![n] =
                            [label |-> [g \in Grids |-> IF nl[g] \in created \cup changed THEN nl[g] ELSE 0],
                             made |-> [u \in Grids |-> IF u \in created THEN next[u] ELSE 0],
                             ended |-> ended]]
    /\ UNCHANGED <<alive, world, rest, close, granted, built, dead, ops, closes, crashes, flips, drops>>

Regroup(n) == Take(n, TRUE)

\* SE-3102: the Registry took the regroup and the answer is lost (the request timed out).
AnswerLost(n) ==
    /\ losses < MaxLostAnswers
    /\ Take(n, FALSE)
    /\ losses' = losses + 1
    /\ UNCHANGED <<queued, recs, unloads>>

\* The same request again finds its parts done, and the node follows the answer. Grids may have docked,
\* come apart or closed since: the next pass sorts those out.
Answered(n) ==
    LET o == out[n] IN
    /\ alive[n]
    /\ o # NoRegroup
    /\ label' = [label EXCEPT ![n] = [g \in Grids |-> IF g \in Sim(n) /\ o.label[g] # 0
                                                       THEN o.label[g] ELSE @[g]]]
    /\ view' = [view EXCEPT ![n] = [u \in Grids |-> IF o.made[u] # 0 THEN o.made[u]
                                                     ELSE IF u \in o.ended THEN 0 ELSE @[u]]]
    /\ held' = [held EXCEPT ![n] = [u \in Grids |-> IF o.made[u] # 0 THEN o.made[u] ELSE @[u]]]
    /\ lost' = [lost EXCEPT ![n] = @ \ o.ended]
    /\ out' = [out EXCEPT ![n] = NoRegroup]
    /\ UNCHANGED <<alive, world, rest, close, owner, ep, next, save, granted, built, dead, saved, wrote, ops,
                   closes, crashes, flips, drops, queued, recs, losses, unloads>>

\* The heartbeat names the node the owner of a unit it has no answer for yet.
HearOwner(n, u) ==
    /\ alive[n]
    /\ owner[u] = n /\ view[n][u] # ep[u]
    /\ view' = [view EXCEPT ![n][u] = ep[u]]
    /\ UNCHANGED <<alive, world, rest, close, label, held, owner, ep, next, save, granted, built, dead, saved,
                   wrote, lost, ops, closes, crashes, flips, drops>>

\* The Registry refuses the whole pass (all or none) and takes each such unit offline from its save;
\* a load puts it on a live node m at a new epoch, which resumes it (one step here). The node hears
\* that it no longer owns the unit and plans again without it. Without CloseWitness the Registry can't
\* tell the defect from a real close: a unit whose last grid was closed after a flip or a load, before its
\* new owner first saved it, comes back from the save, like a crash rolls a unit back (SE-2994). With it
\* only a unit that lost a grid without a close is refused; a grid of that unit the game did close comes
\* back with it.
EndRefused(n) ==
    LET B == EndBlocked(n) IN
    /\ alive[n]
    /\ out[n] = NoRegroup
    /\ B # {}
    /\ \A u \in B : owner[u] = n /\ ep[u] = view[n][u] /\ granted[u] = None
    /\ \E m \in Nodes :
        /\ alive[m]
        /\ owner' = [u \in Grids |-> IF u \in B THEN m ELSE owner[u]]
        /\ ep' = [u \in Grids |-> IF u \in B THEN next[u] ELSE ep[u]]
        /\ next' = [u \in Grids |-> IF u \in B THEN next[u] + 1 ELSE next[u]]
        /\ view' = [view EXCEPT ![n] = [u \in Grids |-> IF u \in B THEN 0 ELSE @[u]],
                                ![m] = [u \in Grids |-> IF u \in B THEN next[u] ELSE @[u]]]
    /\ dead' = dead \ UNION {save[u] : u \in B}
    /\ lost' = [lost EXCEPT ![n] = @ \ B]
    /\ UNCHANGED <<alive, world, rest, close, label, held, save, granted, built, saved, wrote, ops,
                   closes, crashes, flips, drops>>

\* SE-2943: the defect the end guard stands against: a node loses the grids of a unit it got (a flip,
\* a load) before its first save of it, without a close (dd0ecf0c: a reconcile queued as the shadow
\* ran after the end marker had started the unit, and closed its grids).
Drop(n, u) ==
    LET s == GridsOf(n, u) IN
    /\ alive[n]
    /\ drops < MaxDrops
    /\ owner[u] = n /\ ep[u] = view[n][u] /\ held[n][u] = ep[u]
    /\ wrote[u] # <<n, ep[u]>>
    /\ s # {}
    /\ world' = [world EXCEPT ![n] = {C \ s : C \in @} \ {{}}]
    /\ rest' = [rest EXCEPT ![n] = {p \in @ : p \cap s = {}}]
    /\ close' = [close EXCEPT ![n] = {p \in @ : p \cap s = {}}]
    /\ label' = [label EXCEPT ![n] = [g \in Grids |-> IF g \in s THEN 0 ELSE @[g]]]
    /\ drops' = drops + 1
    /\ lost' = [lost EXCEPT ![n] = @ \cup {u}]
    /\ UNCHANGED <<alive, view, held, owner, ep, next, save, granted, built, dead, saved, wrote, ops,
                   closes, crashes, flips>>

\* The owner's periodic auto-save of a unit.
AutoSave(n, u) ==
    /\ alive[n]
    /\ u \notin OutUnits(n)
    /\ view[n][u] # 0 /\ owner[u] = n /\ ep[u] = view[n][u]
    /\ GridsOf(n, u) # {}
    /\ save[u] # GridsOf(n, u)
    /\ save' = [save EXCEPT ![u] = GridsOf(n, u)]
    /\ saved' = saved \cup GridsOf(n, u)
    /\ wrote' = [wrote EXCEPT ![u] = <<n, ep[u]>>]
    /\ UNCHANGED <<alive, world, rest, close, label, view, held, owner, ep, next, granted, built, dead, ops,
                   closes, crashes, flips, drops, lost>>

\* A node that owns a unit whose root grid it does not simulate resumes it from the auto-save
\* (it materializes the saved grids, replacing any entity of the same id).
Resume(n, u) ==
    /\ alive[n]
    /\ u \notin OutUnits(n)
    /\ view[n][u] # 0 /\ owner[u] = n /\ ep[u] = view[n][u]
    /\ u \notin Sim(n)
    /\ HeldGuard => held[n][u] # ep[u]
    /\ save[u] # {}
    /\ world' = [world EXCEPT ![n] = ({C \ save[u] : C \in @} \ {{}}) \cup {save[u]}]
    /\ rest' = [rest EXCEPT ![n] = {p \in @ : p \cap save[u] = {}}]
    /\ close' = [close EXCEPT ![n] = {p \in @ : p \cap save[u] = {}}]
    /\ label' = [label EXCEPT ![n] = [g \in Grids |-> IF g \in save[u] THEN u ELSE @[g]]]
    /\ held' = [held EXCEPT ![n][u] = ep[u]]
    /\ lost' = [lost EXCEPT ![n] = @ \ {u}]
    /\ UNCHANGED <<alive, view, owner, ep, next, save, granted, built, dead, saved, ops, closes,
                   crashes, flips, drops, wrote>>

-----------------------------------------------------------------------------
(* Ownership, as single steps (GhostFlip.tla has them in full) *)

Grant(u, m) ==
    /\ flips < MaxFlips
    /\ owner[u] \in Nodes /\ alive[owner[u]] /\ alive[m] /\ m # owner[u]
    /\ granted[u] = None
    /\ granted' = [granted EXCEPT ![u] = m]
    /\ UNCHANGED <<alive, world, rest, close, label, view, held, owner, ep, next, save, built, dead, saved,
                   ops, closes, crashes, flips, drops, wrote, lost>>

\* The flip: only a unit that is one group of its own (nothing docked to it or resting on it from
\* another unit, no new grid in it) with its root grid here. The final state is saved; the unit's
\* grids, their docks and contacts go to the target together. Announcement and stop are one step: without
\* StopGuard the announcement may be older than any grid that is docked to the unit now.
Flip(u) ==
    LET n == owner[u]
        m == granted[u]
        s == GridsOf(n, u)
    IN
    /\ m \in Nodes /\ n \in Nodes
    /\ alive[n] /\ alive[m] /\ view[n][u] = ep[u]
    /\ u \notin OutUnits(n)
    /\ u \in s /\ (StopGuard => Group(n, u) = s)
    /\ s \cap Sim(m) = {}
    /\ world' = [world EXCEPT ![n] = {C \ s : C \in @} \ {{}},
                              ![m] = @ \cup ({C \cap s : C \in world[n]} \ {{}})]
    /\ rest' = [rest EXCEPT ![n] = {p \in @ : p \cap s = {}},
                            ![m] = @ \cup {p \in rest[n] : p \subseteq s}]
    /\ close' = [close EXCEPT ![n] = {p \in @ : p \cap s = {}},
                              ![m] = @ \cup {p \in close[n] : p \subseteq s}]
    /\ label' = [label EXCEPT ![n] = [g \in Grids |-> IF g \in s THEN 0 ELSE @[g]],
                              ![m] = [g \in Grids |-> IF g \in s THEN u ELSE @[g]]]
    /\ view' = [view EXCEPT ![n][u] = 0, ![m][u] = next[u]]
    /\ held' = [held EXCEPT ![m][u] = next[u]]
    /\ owner' = [owner EXCEPT ![u] = m]
    /\ ep' = [ep EXCEPT ![u] = next[u]]
    /\ next' = [next EXCEPT ![u] = @ + 1]
    /\ save' = [save EXCEPT ![u] = s]
    /\ saved' = saved \cup s
    \* The source writes the final state, at its own epoch: the target has saved nothing of it yet.
    /\ wrote' = [wrote EXCEPT ![u] = <<n, ep[u]>>]
    /\ granted' = [granted EXCEPT ![u] = None]
    /\ flips' = flips + 1
    /\ lost' = [k \in Nodes |-> lost[k] \ {u}]
    /\ UNCHANGED <<alive, built, dead, ops, closes, crashes, drops>>

\* The owner gives a grant back while the unit can't flip (docked to another unit, a new grid in
\* it, its root gone); the target's loss ends it too.
GiveBack(u) ==
    /\ granted[u] # None
    /\ \/ ~alive[granted[u]]
       \/ owner[u] \in Nodes /\ alive[owner[u]]
          /\ LET s == GridsOf(owner[u], u) IN ~(u \in s /\ Group(owner[u], u) = s)
    /\ granted' = [granted EXCEPT ![u] = None]
    /\ UNCHANGED <<alive, world, rest, close, label, view, held, owner, ep, next, save, built, dead, saved,
                   ops, closes, crashes, flips, drops, wrote, lost>>

\* A node process is lost with everything it simulated. A grid it closed comes back with the
\* auto-save of its unit that still holds it.
Crash(n) ==
    /\ alive[n]
    /\ crashes < MaxCrashes
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ world' = [world EXCEPT ![n] = {}]
    /\ rest' = [rest EXCEPT ![n] = {}]
    /\ close' = [close EXCEPT ![n] = {}]
    /\ label' = [label EXCEPT ![n] = [g \in Grids |-> 0]]
    /\ view' = [view EXCEPT ![n] = [u \in Grids |-> 0]]
    /\ held' = [held EXCEPT ![n] = [u \in Grids |-> 0]]
    /\ dead' = dead \ UNION {save[u] : u \in {v \in Grids : owner[v] = n}}
    /\ crashes' = crashes + 1
    /\ lost' = [lost EXCEPT ![n] = {}]
    /\ UNCHANGED <<owner, ep, next, save, granted, built, saved, ops, closes, flips, drops, wrote>>

\* A restarted process comes back empty, under a new node epoch.
Restart(n) ==
    /\ ~alive[n]
    /\ alive' = [alive EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<world, rest, close, label, view, held, owner, ep, next, save, granted, built, dead, saved,
                   ops, closes, crashes, flips, drops, wrote, lost>>

\* The Registry gives a lost owner's unit to a live node at a new epoch.
RegReassign(u, m) ==
    /\ owner[u] \in Nodes /\ ~alive[owner[u]]
    /\ alive[m]
    /\ granted[u] = None
    /\ owner' = [owner EXCEPT ![u] = m]
    /\ ep' = [ep EXCEPT ![u] = next[u]]
    /\ next' = [next EXCEPT ![u] = @ + 1]
    /\ view' = [view EXCEPT ![m][u] = next[u]]
    /\ UNCHANGED <<alive, world, rest, close, label, held, save, granted, built, dead, saved, ops, closes,
                   crashes, flips, drops, wrote, lost>>

-----------------------------------------------------------------------------
(* The reconcile (SE-2965) *)

\* Every heartbeat answer queues a reconcile for each unit the node has a state of. The game
\* thread runs it later and reads the node's role then, not the role it had when it was queued
\* (SE-2943).
QueueReconcile(n, u) ==
    /\ alive[n]
    /\ recs < MaxReconciles
    /\ view[n][u] # 0
    /\ u \notin queued[n]
    /\ queued' = [queued EXCEPT ![n] = @ \cup {u}]
    /\ recs' = recs + 1
    /\ UNCHANGED <<alive, world, rest, close, label, view, held, owner, ep, next, save, granted, built, dead,
                   saved, wrote, lost, ops, closes, crashes, flips, drops>>

\* The queued reconcile runs. The owner keeps the unit's grids (its resume is Resume). A node
\* that does not own the unit is a ghost of it: another node owns it, or its row ended and the node
\* forgot it, which reads the same. Finding the unit's root grid simulated here, it closes that grid
\* and the grids it counts in the unit ("owned elsewhere"). The close is no Close: nobody removed
\* the grid, so it is not dead. After a merge the root grid of the ended unit is still here, as a
\* grid of the unit that took it: ReconcileGuard keeps it.
RunReconcile(n, u) ==
    LET s == {u} \cup GridsOf(n, u)
        closing == /\ view[n][u] = 0
                   /\ u \in Sim(n)
                   /\ ReconcileGuard => label[n][u] \in {0, u}
    IN
    /\ alive[n]
    /\ u \in queued[n]
    /\ queued' = [queued EXCEPT ![n] = @ \ {u}]
    /\ IF closing
       THEN /\ world' = [world EXCEPT ![n] = {C \ s : C \in @} \ {{}}]
            /\ rest' = [rest EXCEPT ![n] = {p \in @ : p \cap s = {}}]
            /\ close' = [close EXCEPT ![n] = {p \in @ : p \cap s = {}}]
            /\ label' = [label EXCEPT ![n] = [g \in Grids |-> IF g \in s THEN 0 ELSE @[g]]]
       ELSE UNCHANGED <<world, rest, close, label>>
    \* SE-2994: a close the cluster makes is no close by the game: a unit the node holds loses the grid.
    /\ lost' = [lost EXCEPT ![n] = IF closing THEN @ \cup ({label[n][g] : g \in s} \ {0}) ELSE @]
    /\ UNCHANGED <<alive, view, held, owner, ep, next, save, granted, built, dead, saved, wrote, ops,
                   closes, crashes, flips, drops, recs>>

(* The unload of a unit nobody is near, and its load (GhostFlip.tla has the messages) *)

\* The owner parks the unit: it saves the final state, closes the grids, and the Registry takes the unit
\* offline at a new epoch. One step: a refused park changes nothing.
Unload(n, u) ==
    LET s == GridsOf(n, u) IN
    /\ unloads < MaxUnloads
    /\ alive[n]
    /\ u \notin OutUnits(n)
    /\ owner[u] = n /\ view[n][u] = ep[u] /\ granted[u] = None
    /\ s # {} /\ (ParkGuard => \A g \in s : Comp(n, g) \subseteq s)
    /\ world' = [world EXCEPT ![n] = {C \ s : C \in @} \ {{}}]
    /\ rest' = [rest EXCEPT ![n] = {p \in @ : p \cap s = {}}]
    /\ close' = [close EXCEPT ![n] = {p \in @ : p \cap s = {}}]
    /\ label' = [label EXCEPT ![n] = [g \in Grids |-> IF g \in s THEN 0 ELSE @[g]]]
    /\ view' = [view EXCEPT ![n][u] = 0]
    /\ owner' = [owner EXCEPT ![u] = Offline]
    /\ ep' = [ep EXCEPT ![u] = next[u]]
    /\ next' = [next EXCEPT ![u] = @ + 1]
    /\ save' = [save EXCEPT ![u] = s]
    /\ saved' = saved \cup s
    /\ wrote' = [wrote EXCEPT ![u] = <<n, ep[u]>>]
    /\ lost' = [lost EXCEPT ![n] = @ \ {u}]
    /\ unloads' = unloads + 1
    /\ UNCHANGED <<alive, held, granted, built, dead, ops, closes, crashes, flips, drops, queued, recs, out,
                   losses>>

\* Somebody is near again: a live node gets the unit at a new epoch and resumes it from the save (Resume).
Load(m, u) ==
    /\ alive[m]
    /\ owner[u] = Offline
    /\ owner' = [owner EXCEPT ![u] = m]
    /\ ep' = [ep EXCEPT ![u] = next[u]]
    /\ next' = [next EXCEPT ![u] = @ + 1]
    /\ view' = [view EXCEPT ![m][u] = next[u]]
    /\ UNCHANGED <<alive, world, rest, close, label, held, save, granted, built, dead, saved, wrote, lost, ops,
                   closes, crashes, flips, drops, queued, recs, out, losses, unloads>>

-----------------------------------------------------------------------------
\* Everything but the reconciles and the unloads.
Step ==
    \/ \E n \in Nodes, g \in Grids : Build(n, g) \/ Close(n, g)
    \/ \E n \in Nodes : Link(n) \/ Unlink(n) \/ Land(n) \/ Lift(n) \/ Depart(n) \/ Regroup(n)
                        \/ Crash(n) \/ Restart(n) \/ EndRefused(n)
    \/ \E n \in Nodes, u \in Grids : AutoSave(n, u) \/ Resume(n, u) \/ Grant(u, n)
                                     \/ RegReassign(u, n) \/ Drop(n, u) \/ HearOwner(n, u)
    \/ \E u \in Grids : Flip(u) \/ GiveBack(u)

\* No other step touches the queue or the regroup still out, but a crash loses the node's.
Next ==
    \/ /\ Step
       /\ queued' = [n \in Nodes |-> IF alive'[n] THEN queued[n] ELSE {}]
       /\ out' = [n \in Nodes |-> IF alive'[n] THEN out[n] ELSE NoRegroup]
       /\ UNCHANGED <<recs, losses, unloads>>
    \/ /\ \E n \in Nodes, u \in Grids : QueueReconcile(n, u) \/ RunReconcile(n, u)
       /\ UNCHANGED <<out, losses, unloads>>
    \/ \E n \in Nodes : AnswerLost(n) \/ Answered(n)
    \/ \E n \in Nodes, u \in Grids : Unload(n, u) \/ Load(n, u)

Spec == Init /\ [][Next]_vars

NodeSymmetry == Permutations(Nodes)

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ \A n \in Nodes : \A g \in Grids : label[n][g] \in Grids \cup {0}
    /\ \A n \in Nodes : rest[n] \subseteq close[n]
    /\ \A u \in Grids : owner[u] \in Nodes \cup {None, Offline} /\ save[u] \subseteq Grids
    /\ \A u \in Grids : granted[u] \in Nodes \cup {None}
    /\ \A u \in Grids : wrote[u][1] \in Nodes \cup {None}
    /\ \A n \in Nodes : queued[n] \subseteq Grids
    /\ \A n \in Nodes : lost[n] \subseteq Grids
    /\ \A n \in Nodes : OutUnits(n) \subseteq Grids

\* U1: no grid is simulated by two live nodes.
OneSim ==
    \A g \in Grids : Cardinality({n \in Nodes : alive[n] /\ g \in Sim(n)}) <= 1

\* U2: no grid is in the auto-saves of two units: a resume of either can't duplicate it.
OneHome ==
    \A g \in Grids : Cardinality({u \in Grids : owner[u] # None /\ g \in save[u]}) <= 1

\* U3: a grid that was saved once stays in the auto-save of a unit with a row until it is closed:
\* a node loss at any moment loses no grid that a save already held.
NoLostGrid ==
    \A g \in saved \ dead : \E u \in Grids : owner[u] # None /\ g \in save[u]

\* U4: a closed grid comes back only with a crash (or, SE-2943, a refused end) that rolls its unit back
\* to an auto-save that still holds it, never because its owner resumed a unit it already held.
NoResurrect ==
    \A n \in Nodes : alive[n] => Sim(n) \cap dead = {}

\* SE-2994: without a loss (MaxDrops = 0) the Registry refuses no end: a unit whose last grid the game
\* closed ends, whether its owner saved it at this epoch or not.
NoEndRefused ==
    \A n \in Nodes : alive[n] => EndBlocked(n) = {}

\* U5: a node counts a grid only in a unit it owns at the row's epoch, except while it still waits for the
\* answer to its regroup.
LabelOwned ==
    \A n \in Nodes : alive[n] /\ out[n] = NoRegroup =>
        \A g \in Sim(n) : label[n][g] = 0 \/ (owner[label[n][g]] = n
                                              /\ ep[label[n][g]] = view[n][label[n][g]])
\* U8: a flip takes every grid that is docked to the unit: none stays on the source while the rest of its
\* component leaves.
WholeFlip ==
    [][\A u \in Grids : Flip(u) =>
         \A C \in world[owner[u]] : C \in world'[owner[u]] \/ C \in world'[granted[u]]]_vars

\* U9: an unload takes every grid that is docked to the unit: none stays loaded while the rest of its component
\* goes offline.
WholeUnload ==
    [][\A n \in Nodes, u \in Grids : Unload(n, u) => world'[n] \subseteq world[n]]_vars

\* U6 (Viktor's rule): a unit pass puts grids that rest on each other into one unit, so they are
\* saved, loaded and flipped together: the pad is there before the ship on it gets physics.
RestTogether ==
    [][\A n \in Nodes : Regroup(n) =>
         \A p \in rest[n] : \A a, b \in p : label'[n][a] = label'[n][b]]_vars

\* U7: a unit pass never splits grids of one unit that are still within the leave gap: no
\* flapping when a contact ends for a moment, and a unit loaded from its save stays whole.
NoFlap ==
    [][\A n \in Nodes : Regroup(n) =>
         \A p \in close[n] : \A a, b \in p :
            (label[n][a] = label[n][b] /\ label[n][a] # 0) => label'[n][a] = label'[n][b]]_vars
=============================================================================
