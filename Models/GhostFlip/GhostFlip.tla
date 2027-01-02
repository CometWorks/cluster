------------------------------ MODULE GhostFlip ------------------------------
(***************************************************************************)
(* Ownership of one simulation unit (a connected grid group) when units,   *)
(* not partitions, are what a node simulates (SE-2837): the Registry's     *)
(* owner row with its unit epoch and the handover grant, pre-sync into the *)
(* target's full-state shadow, the flip announced for wall time T with its *)
(* ack and the end marker, the recovery of a group frozen by a link drop,  *)
(* and node loss with the reload of the group's auto-save. With           *)
(* OfflineUnits (SE-2880) the group can also be unloaded: the owner parks  *)
(* it, saves its final state and offers it, the Registry takes it offline  *)
(* (no node simulates it) and loads it later on a node it names.           *)
(*                                                                         *)
(* README.md in this folder maps the variables and actions to the design   *)
(* in the ticket and lists what is left out.                               *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Nodes,          \* nodes (model values)
    First,          \* the node that simulates the group at the start
    MaxTicks,       \* simulation steps that change the group's state
    MaxGrants,      \* handovers the Registry may grant
    MaxAttempts,    \* announcements of one flip before the source gives it up
    MaxHolds,       \* announcements answered "held" (SE-3029) or not at all by T (SE-3168) that do
                    \* not count among them: what fits into the time the source waits
    MaxLosses,      \* messages lost (a link drop loses whatever was on the wire)
    MaxCrashes,     \* node processes lost
    Arbiter,        \* how the Registry decides a frozen group while a grant is pending:
                    \*   "grantee": names the grant's target (the grant is the new row)
                    \*   "row":     names its row's owner, the source, at a new epoch
                    \*   "probe":   asks the target first; the target's answer is binding
    ResumeNewest,   \* TRUE: a node the Registry names starts from the newest of its own copy,
                    \* its shadow and the auto-save. FALSE: from its own simulated copy, and
                    \* without one from the auto-save.
    Withdraw,       \* TRUE: placement may withdraw a pending grant (SE-2851): the Registry probes
                    \* the grant's target as for a frozen group, and the answer decides
    PreferPrevious, \* TRUE: a lost owner's group goes to the owner before the last flip, if that
                    \* node is not lost (it holds the final state or has saved it). FALSE: to
                    \* any node, by placement.
    SaveAtStop,     \* TRUE: the source writes its final state as the group's auto-save after T
                    \* and drops its copy only once that is written. FALSE: it drops the copy as
                    \* soon as it hears that the target started.
    OfflineUnits,   \* TRUE: placement may unload the group (SE-2880): park, save, offer, offline
    MaxUnloads,     \* unloads placement may ask for
    Overlap,        \* TRUE: the target may find the group inside a grid it simulates (SE-3029): it
                    \* then answers an announcement without the ack, or the end marker without
                    \* starting
    TellOver        \* TRUE: the Registry tells a node that reports a shadow that its grant is over
                    \* (SE-2849). FALSE: only a decision newer than what it has seen ends a shadow

ASSUME /\ First \in Nodes
       /\ Withdraw \in BOOLEAN
       /\ {MaxTicks, MaxGrants, MaxAttempts, MaxHolds, MaxLosses, MaxCrashes} \subseteq Nat
       /\ Arbiter \in {"grantee", "row", "probe"}
       /\ ResumeNewest \in BOOLEAN /\ SaveAtStop \in BOOLEAN /\ PreferPrevious \in BOOLEAN
       /\ OfflineUnits \in BOOLEAN /\ MaxUnloads \in Nat
       /\ Overlap \in BOOLEAN
       /\ TellOver \in BOOLEAN

VARIABLES
    reg,        \* the Registry, durable: owner row (Offline when unloaded) and its epoch, pending
                \* grant, next epoch, nodes it has declared lost, a recovery of the pending grant
                \* in progress, the owner before the last flip, the unloads asked for (a budget)
                \* and the pending one (0 without)
    alive,      \* node -> process is up
    role,       \* node -> "ghost" (no full state), "shadow" (full state, follows deltas),
                \* "sim" (simulates the group), "stopped" (a source past T, holding the final state),
                \* "parked" (an owner unloading the group, holding the final state)
    ver,        \* node -> version of the full state it holds (a shadow's, a sim's, a stopped's)
    uep,        \* node -> unit epoch its role belongs to
    seen,       \* node -> the newest epoch it has acted on (a decision, a start, a finished grant)
    refused,    \* node -> the newest grant epoch it promised the Registry never to start at
    flip,       \* node -> its flip as a source: target, grant epoch, attempt, phase; while parked,
                \* phase "parked" and att the number of the unload it acts on
    msgs,       \* messages on the wire; a handler may take one late, again, or never
    save,       \* version of the group's newest auto-save (shared storage, durable)
    hi,         \* history: the newest version that still exists somewhere it can be resumed from
    ticks, grantsUsed, losses, crashes,     \* budgets used
    unlSeen     \* node -> the newest unload it parked for; an older one is not acted on again

vars == <<reg, alive, role, ver, uep, seen, refused, flip, msgs, save, hi,
          ticks, grantsUsed, losses, crashes, unlSeen>>

Reg == "registry"
NoNode == "none"
Offline == "offline"
NoGrant == [to |-> NoNode, ep |-> 0]
NoFlip == [to |-> NoNode, g |-> 0, att |-> 0, holds |-> 0, phase |-> "idle"]

Max(a, b) == IF a >= b THEN a ELSE b

\* All messages have one shape so that TLC can compare them.
Msg(type, from, to, g, v, att, node, ok) ==
    [type |-> type, from |-> from, to |-> to, g |-> g, v |-> v, att |-> att, node |-> node,
     ok |-> ok]

Send(m) == msgs' = msgs \cup {m}

\* A block's safe zone belongs to its simulation. Ghosts and shadows carry its builder
\* only. AtT closes the source zone and only entry to sim can restore it.
\* Unsaved enforcement copies on nearby nodes do not simulate the block.
Simulating(n) == alive[n] /\ role[n] = "sim"

-----------------------------------------------------------------------------
(* The Registry's decisions *)

\* The owner row names o at epoch e. A node acts on a decision only if it is newer than anything
\* it acted on before.
Dec(to, o, e) == Msg("decision", Reg, to, e, 0, 0, o, FALSE)

\* The Registry writes its row and tells the nodes in tell and the new owner.
SetOwner(o, e, tell) ==
    /\ reg' = [reg EXCEPT !.owner = o, !.ep = e, !.grant = NoGrant, !.next = Max(@, e + 1),
                          !.rec = FALSE, !.pend = 0]
    /\ msgs' = msgs \cup {Dec(x, o, e) : x \in tell \cup {o}}

\* The grant's target becomes the owner at the grant's epoch.
Commit(tell) ==
    /\ msgs' = msgs \cup {Dec(x, reg.grant.to, reg.grant.ep) : x \in tell \cup {reg.grant.to}}
    /\ reg' = [reg EXCEPT !.owner = reg.grant.to, !.ep = reg.grant.ep, !.grant = NoGrant,
                          !.next = Max(@, reg.grant.ep + 1), !.rec = FALSE, !.prev = reg.owner,
                          !.pend = 0]

\* The source keeps the group at a new epoch, which outdates the grant. A source the Registry
\* has declared lost is replaced by any node it has not; that node loads what it has (Resume).
Revert(tell) ==
    IF reg.owner \notin reg.lost
       THEN SetOwner(reg.owner, reg.next, tell)
       ELSE \E o \in Nodes \ reg.lost : SetOwner(o, reg.next, tell)

-----------------------------------------------------------------------------
(* Simulation and auto-save *)

Tick(n) ==
    /\ Simulating(n)
    /\ ticks < MaxTicks
    /\ ticks' = ticks + 1
    /\ ver' = [ver EXCEPT ![n] = @ + 1]
    /\ hi' = Max(hi, ver[n] + 1)
    \* With a grant in hand the source streams its deltas to the target's shadow.
    /\ msgs' = IF flip[n].to # NoNode
                  THEN msgs \cup {Msg("delta", n, flip[n].to, flip[n].g, ver[n] + 1, 0, NoNode,
                                      FALSE)}
                  ELSE msgs
    /\ UNCHANGED <<reg, alive, role, uep, seen, refused, flip, save, grantsUsed, losses,
                   crashes, unlSeen>>

AutoSave(n) ==
    /\ Simulating(n)
    /\ save < ver[n]
    /\ save' = ver[n]
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, msgs, hi, ticks,
                   grantsUsed, losses, crashes, unlSeen>>

-----------------------------------------------------------------------------
(* Pre-sync *)

\* Placement decides that t should simulate the group: the Registry grants it the next epoch and
\* tells the owner. The grant is only a permission (ticket, "Prepared flip and link loss").
RegGrant(t) ==
    /\ grantsUsed < MaxGrants
    /\ reg.grant = NoGrant
    /\ reg.owner # Offline
    /\ t # reg.owner
    /\ {t, reg.owner} \cap reg.lost = {}
    /\ grantsUsed' = grantsUsed + 1
    \* SE-2880: a grant drops an unload not acted on yet.
    /\ reg' = [reg EXCEPT !.grant = [to |-> t, ep |-> reg.next], !.next = @ + 1, !.pend = 0]
    /\ Send(Msg("grant", Reg, reg.owner, reg.next, 0, 0, t, FALSE))
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, losses,
                   crashes, unlSeen>>

\* The source takes a grant once and starts the target's shadow with a snapshot.
OnGrant(m) ==
    LET n == m.to IN
    /\ m.type = "grant"
    /\ alive[n] /\ role[n] = "sim"
    /\ m.g > uep[n] /\ m.g > flip[n].g /\ m.g > seen[n]
    /\ flip' = [flip EXCEPT ![n] = [to |-> m.node, g |-> m.g, att |-> 0, holds |-> 0,
                                     phase |-> "idle"]]
    /\ Send(Msg("delta", n, m.node, m.g, ver[n], 0, NoNode, FALSE))
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The target's shadow applies the snapshot and the deltas; it does not simulate.
OnDelta(m) ==
    LET t == m.to IN
    /\ m.type = "delta"
    /\ alive[t]
    /\ m.g > refused[t] /\ m.g > seen[t]
    /\ \/ role[t] = "ghost"
       \/ role[t] = "shadow" /\ (uep[t] < m.g \/ (uep[t] = m.g /\ ver[t] < m.v))
    /\ role' = [role EXCEPT ![t] = "shadow"]
    /\ uep' = [uep EXCEPT ![t] = m.g]
    /\ ver' = [ver EXCEPT ![t] = m.v]
    /\ UNCHANGED <<reg, alive, seen, refused, flip, msgs, save, hi, ticks, grantsUsed, losses,
                   crashes, unlSeen>>

-----------------------------------------------------------------------------
(* The flip *)

\* "I release at wall time T", at least one link delay ahead. The attempt number stands for T.
\* An announcement the target answered "held" in time is not one of the MaxAttempts (OnHeld).
Announce(n) ==
    /\ Simulating(n)
    /\ flip[n].to # NoNode /\ flip[n].phase = "idle"
    /\ flip[n].att - flip[n].holds < MaxAttempts
    /\ flip' = [flip EXCEPT ![n].att = @ + 1, ![n].phase = "announced"]
    /\ Send(Msg("announce", n, flip[n].to, flip[n].g, 0, flip[n].att + 1, NoNode, FALSE))
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The target's answers to one announcement: the ack, or "held" (SE-3029). It gives one of them.
Ack(m) == Msg("ack", m.to, m.from, m.g, 0, m.att, NoNode, FALSE)
Held(m) == Msg("held", m.to, m.from, m.g, 0, m.att, NoNode, FALSE)

OnAnnounce(m) ==
    LET t == m.to IN
    /\ m.type = "announce"
    /\ alive[t] /\ role[t] = "shadow" /\ uep[t] = m.g /\ refused[t] < m.g
    /\ Ack(m) \notin msgs /\ Held(m) \notin msgs
    /\ Send(Ack(m))
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks,
                   grantsUsed, losses, crashes, unlSeen>>

\* SE-3029: where the group will be at T it is inside a grid the target simulates. Started there,
\* the two would tear each other apart. The shadow answers this announcement without the ack, so the
\* source keeps the group at T (AtT) and announces again, or gives the grant back when it is out of
\* attempts (Abandon).
HoldAnnounce(m) ==
    LET t == m.to IN
    /\ Overlap
    /\ m.type = "announce"
    /\ alive[t] /\ role[t] = "shadow" /\ uep[t] = m.g /\ refused[t] < m.g
    /\ Ack(m) \notin msgs /\ Held(m) \notin msgs
    /\ Send(Held(m))
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks,
                   grantsUsed, losses, crashes, unlSeen>>

\* SE-3029: the source hears "held" for the T it waits for. The grid in the way may leave, so this
\* announcement is not counted among the attempts: the source announces again for as long as it
\* waits (MaxHolds answers fit into that time). A "held" that comes after T, or after the wait is
\* used up, changes nothing, and its announcement counts like one that got no answer.
OnHeld(m) ==
    LET n == m.to IN
    /\ m.type = "held"
    /\ alive[n] /\ role[n] = "sim"
    /\ flip[n].g = m.g /\ flip[n].att = m.att /\ flip[n].phase = "announced"
    /\ flip[n].holds < MaxHolds
    /\ flip' = [flip EXCEPT ![n].holds = @ + 1, ![n].phase = "held"]
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, msgs, save, hi, ticks,
                   grantsUsed, losses, crashes, unlSeen>>

\* Only the ack of this T counts.
OnAck(m) ==
    LET n == m.to IN
    /\ m.type = "ack"
    /\ alive[n] /\ role[n] = "sim"
    /\ flip[n].g = m.g /\ flip[n].att = m.att /\ flip[n].phase = "announced"
    /\ flip' = [flip EXCEPT ![n].phase = "acked"]
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, msgs, save, hi, ticks,
                   grantsUsed, losses, crashes, unlSeen>>

\* Wall time T on the source. With the ack in hand it stops and sends the final state with the end
\* marker; without it, it keeps the group and its deltas go on (the target sees deltas after T).
\* SE-2945: the stopped version includes the plugins' per-grid hints. The source captures
\* them only on the acked branch. Repeated end messages and StopSave use that same copy.
\* OnEnd delivers them on entry to sim. Leaving stopped means Left for a new owner or
\* Stayed for a local resume. A crash before capture may lose hints (the SDK allows this).
AtT(n) ==
    /\ Simulating(n)
    /\ flip[n].phase \in {"announced", "held", "acked"}
    /\ IF flip[n].phase = "acked"
          THEN /\ role' = [role EXCEPT ![n] = "stopped"]
               /\ Send(Msg("end", n, flip[n].to, flip[n].g, ver[n], 0, NoNode, FALSE))
               /\ UNCHANGED flip
          ELSE /\ flip' = [flip EXCEPT ![n].phase = "idle"]
               /\ UNCHANGED <<role, msgs>>
    /\ UNCHANGED <<reg, alive, ver, uep, seen, refused, save, hi, ticks, grantsUsed, losses,
                   crashes, unlSeen>>

\* SE-3168: at T the target has not answered at all: its game thread stands still, and the answer may
\* come later. The source keeps the group as in AtT, but this announcement is not one of the
\* MaxAttempts. MaxHolds bounds it like the "held" ones.
Unanswered(n) ==
    /\ Simulating(n)
    /\ flip[n].phase = "announced"
    /\ flip[n].holds < MaxHolds
    /\ flip' = [flip EXCEPT ![n].holds = @ + 1, ![n].phase = "idle"]
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, msgs, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* Out of attempts, the source keeps the group and gives the grant back. A grant is used once.
Abandon(n) ==
    /\ Simulating(n)
    /\ flip[n].to # NoNode /\ flip[n].phase = "idle"
    /\ flip[n].att - flip[n].holds = MaxAttempts
    /\ flip' = [flip EXCEPT ![n] = NoFlip]
    /\ seen' = [seen EXCEPT ![n] = Max(@, flip[n].g)]
    /\ Send(Msg("abandon", n, Reg, flip[n].g, 0, 0, NoNode, FALSE))
    /\ UNCHANGED <<reg, alive, role, ver, uep, refused, save, hi, ticks, grantsUsed, losses,
                   crashes, unlSeen>>

RegOnAbandon(m) ==
    /\ m.type = "abandon" /\ m.to = Reg
    /\ reg.grant.ep = m.g
    /\ reg' = [reg EXCEPT !.grant = NoGrant, !.rec = FALSE]
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, msgs, save, hi, ticks,
                   grantsUsed, losses, crashes, unlSeen>>

\* The target's answer to an end marker it does not start on (SE-3029).
NoStart(m) == Msg("overlap", m.to, m.from, m.g, 0, 0, NoNode, FALSE)

\* SE-3029: the final state puts the group inside a grid the target simulates (the hold at the
\* announcement looked ahead and missed it). The shadow takes the final state and does not start.
\* It makes no promise: the stopped source asks the Registry (Query), whose probe binds the target
\* as for any frozen group, and the source resumes. Once this answer is lost the model lets a
\* repeated end marker start the target (the grid in the way may have left). The code allows less:
\* a repeated final state has the stamp the shadow holds and is refused.
RefuseEnd(m) ==
    LET t == m.to IN
    /\ Overlap
    /\ m.type = "end"
    /\ alive[t] /\ role[t] = "shadow" /\ uep[t] = m.g /\ refused[t] < m.g /\ seen[t] < m.g
    /\ NoStart(m) \notin msgs
    /\ ver' = [ver EXCEPT ![t] = m.v]
    /\ Send(NoStart(m))
    /\ UNCHANGED <<reg, alive, role, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The target starts simulating only when the end marker arrives, and tells the source (which may
\* then drop its copy) and the Registry (which moves its row). The final version includes
\* the resting pose. Restoring Havok sleep on arrival is local to the target, before its
\* next movement update. The station/ship rig checks this physics assumption.
OnEnd(m) ==
    LET t == m.to IN
    /\ m.type = "end"
    /\ alive[t] /\ role[t] = "shadow" /\ uep[t] = m.g /\ refused[t] < m.g /\ seen[t] < m.g
    /\ NoStart(m) \notin msgs
    /\ role' = [role EXCEPT ![t] = "sim"]
    /\ ver' = [ver EXCEPT ![t] = m.v]
    /\ seen' = [seen EXCEPT ![t] = m.g]
    /\ msgs' = msgs \cup {Msg("started", t, m.from, m.g, 0, 0, NoNode, FALSE),
                          Msg("started", t, Reg, m.g, 0, 0, NoNode, FALSE)}
    /\ UNCHANGED <<reg, alive, uep, refused, flip, save, hi, ticks, grantsUsed, losses,
                   crashes, unlSeen>>

\* A stopped source may drop its final state: with SaveAtStop only once it is saved.
MayDrop(n) == /\ role[n] = "stopped" /\ SaveAtStop => save >= ver[n]
              /\ role[n] = "parked" => save >= ver[n]

\* With SaveAtStop the source writes its final state after T.
StopSave(n) ==
    /\ SaveAtStop
    /\ alive[n] /\ role[n] = "stopped" /\ save < ver[n]
    /\ save' = ver[n]
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, msgs, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

OnStarted(m) ==
    LET n == m.to IN
    /\ m.type = "started" /\ m.to # Reg
    /\ alive[n] /\ role[n] = "stopped" /\ flip[n].g = m.g /\ MayDrop(n)
    /\ role' = [role EXCEPT ![n] = "ghost"]
    /\ ver' = [ver EXCEPT ![n] = 0]
    /\ flip' = [flip EXCEPT ![n] = NoFlip]
    /\ seen' = [seen EXCEPT ![n] = Max(@, m.g)]
    /\ UNCHANGED <<reg, alive, uep, refused, msgs, save, hi, ticks, grantsUsed, losses,
                   crashes, unlSeen>>

\* The target repeats its start to the Registry (the heartbeat's unit report, abstracted).
Report(n) ==
    LET m == Msg("started", n, Reg, uep[n], 0, 0, NoNode, FALSE) IN
    /\ Simulating(n)
    /\ m \notin msgs
    /\ Send(m)
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

RegOnStarted(m) ==
    /\ m.type = "started" /\ m.to = Reg
    /\ reg.grant.ep = m.g
    /\ Commit({reg.owner})
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

-----------------------------------------------------------------------------
(* A frozen group: the nodes ask the Registry *)

\* A source past T without the target's start, or a shadow without an end marker, holds the group
\* fenced and asks the Registry who owns it. ok: a shadow asks, about the grant g.
Query(n) ==
    LET g == IF role[n] = "stopped" THEN flip[n].g ELSE uep[n]
        q == Msg("query", n, Reg, g, 0, 0, NoNode, role[n] = "shadow")
    IN  /\ alive[n] /\ role[n] \in {"stopped", "shadow"}
        /\ q \notin msgs
        /\ Send(q)
        /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks,
                       grantsUsed, losses, crashes, unlSeen>>

Probe == Msg("probe", Reg, reg.grant.to, reg.grant.ep, 0, 0, NoNode, FALSE)

\* SE-3446: the question of a shadow whose grant is older than the pending one doesn't count. It would
\* end the new grant. That shadow's end is RegGrantOver's.
RegOnQuery(m) ==
    /\ m.type = "query"
    /\ ~(m.ok /\ reg.grant # NoGrant /\ m.g < reg.grant.ep)
    /\ IF reg.grant # NoGrant
          THEN CASE Arbiter = "grantee" -> Commit({reg.owner, m.from})
                 [] Arbiter = "row"     -> Revert({m.from})
                 [] Arbiter = "probe"   -> /\ Probe \notin msgs \/ ~reg.rec
                                           /\ Send(Probe)
                                           /\ reg' = [reg EXCEPT !.rec = TRUE]
          ELSE /\ Dec(m.from, reg.owner, reg.ep) \notin msgs
               /\ Send(Dec(m.from, reg.owner, reg.ep))
               /\ UNCHANGED reg
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The Registry repeats a grant until the source takes it or gives it back.
RegResendGrant ==
    LET m == Msg("grant", Reg, reg.owner, reg.grant.ep, 0, 0, reg.grant.to, FALSE) IN
    /\ reg.grant # NoGrant /\ ~reg.rec /\ reg.owner \notin reg.lost
    /\ m \notin msgs
    /\ Send(m)
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The Registry asks again until the target answers.
RegReprobe ==
    /\ reg.rec /\ reg.grant # NoGrant /\ reg.grant.to \notin reg.lost
    /\ Probe \notin msgs
    /\ Send(Probe)
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The target's answer binds it: started, or a promise never to start at this grant. An owner
\* that started at the grant and has parked since still answers started (SE-2969): a refused
\* offer thaws it at that epoch.
OnProbe(m) ==
    LET t == m.to
        started == role[t] \in {"sim", "parked"} /\ uep[t] = m.g
        \* v = 1: the target holds a shadow of this grant.
        shadow == IF role[t] = "shadow" /\ uep[t] = m.g THEN 1 ELSE 0
        a == Msg("answer", t, Reg, m.g, shadow, 0, NoNode, started)
    IN  /\ m.type = "probe"
        /\ alive[t]
        /\ a \notin msgs \/ (~started /\ refused[t] < m.g)
        /\ refused' = IF started THEN refused ELSE [refused EXCEPT ![t] = Max(@, m.g)]
        /\ Send(a)
        /\ UNCHANGED <<reg, alive, role, ver, uep, seen, flip, save, hi, ticks, grantsUsed,
                       losses, crashes, unlSeen>>

\* A refusal returns the group to the source at a new epoch. Without the source (lost) the target
\* takes it at that epoch if it holds a shadow; if not, the grant ends and RegReassign decides.
RegOnAnswer(m) ==
    /\ m.type = "answer"
    /\ reg.grant.ep = m.g
    /\ IF m.ok
          THEN Commit({reg.owner})
          ELSE IF reg.owner \notin reg.lost
                  THEN SetOwner(reg.owner, reg.next, {reg.grant.to})
                  ELSE IF m.v = 1
                          THEN SetOwner(reg.grant.to, reg.next, {})
                          ELSE /\ reg' = [reg EXCEPT !.grant = NoGrant, !.rec = FALSE]
                               /\ UNCHANGED msgs
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* What a node starts from when the Registry names it.
Resume(n) ==
    IF ResumeNewest
       THEN Max(save, IF role[n] \in {"sim", "stopped", "parked", "shadow"} THEN ver[n] ELSE 0)
       ELSE IF role[n] \in {"sim", "stopped", "parked"} THEN ver[n] ELSE save

OnDecision(m) ==
    LET n == m.to IN
    /\ m.type = "decision"
    /\ alive[n] /\ m.g > seen[n]
    \* A decision that names n from before the grant n has taken is outdated by that grant.
    /\ m.node = n => m.g > flip[n].g
    /\ m.node # n => MayDrop(n)
    /\ seen' = [seen EXCEPT ![n] = m.g]
    /\ flip' = [flip EXCEPT ![n] = NoFlip]
    /\ IF m.node = n
          THEN /\ role' = [role EXCEPT ![n] = "sim"]
               /\ uep' = [uep EXCEPT ![n] = m.g]
               /\ ver' = [ver EXCEPT ![n] = Resume(n)]
          ELSE /\ role' = [role EXCEPT ![n] = "ghost"]
               /\ ver' = [ver EXCEPT ![n] = 0]
               /\ UNCHANGED uep
    /\ UNCHANGED <<reg, alive, refused, msgs, save, hi, ticks, grantsUsed, losses, crashes, unlSeen>>

\* SE-2849: a node reports a shadow of a grant that is no longer pending (given back, or decided),
\* and the row doesn't name it as the owner. The Registry says so, with that grant's epoch. An
\* answer to its query names the owner at the row's epoch, which a grant given back leaves as it
\* was, so a node that has seen that epoch ignores it. The code gives the same answer when the unit
\* has no row any more; the model has no end of a unit.
RegGrantOver(n) ==
    LET m == Msg("over", Reg, n, uep[n], 0, 0, NoNode, FALSE) IN
    /\ TellOver
    /\ alive[n] /\ role[n] = "shadow" /\ reg.grant.ep # uep[n] /\ reg.owner # n
    /\ m \notin msgs
    /\ Send(m)
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The shadow of that grant ends; one of a newer grant stays. A late delta or end marker of the
\* grant finds it refused.
OnGrantOver(m) ==
    LET n == m.to IN
    /\ m.type = "over"
    /\ alive[n] /\ role[n] = "shadow" /\ uep[n] = m.g
    /\ role' = [role EXCEPT ![n] = "ghost"]
    /\ ver' = [ver EXCEPT ![n] = 0]
    /\ refused' = [refused EXCEPT ![n] = Max(@, m.g)]
    /\ UNCHANGED <<reg, alive, uep, seen, flip, msgs, save, hi, ticks, grantsUsed, losses,
                   crashes, unlSeen>>

\* The owner's heartbeat, abstracted: the Registry tells the owner again when its decision was lost.
RegResend ==
    /\ reg.owner # Offline /\ reg.owner \notin reg.lost
    /\ Dec(reg.owner, reg.owner, reg.ep) \notin msgs
    /\ Send(Dec(reg.owner, reg.owner, reg.ep))
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

-----------------------------------------------------------------------------
(* Failures *)

\* A link drop loses what was on the wire.
Lose(m) ==
    /\ losses < MaxLosses
    /\ losses' = losses + 1
    /\ msgs' = msgs \ {m}
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   crashes, unlSeen>>

HoldsHi(n) == alive[n] /\ role[n] \in {"sim", "stopped", "parked"} /\ ver[n] = hi

\* A node is lost with its memory. If it held the newest state alone, what survives is the
\* auto-save (the design accepts that loss).
Crash(n) ==
    /\ crashes < MaxCrashes
    /\ alive[n]
    /\ crashes' = crashes + 1
    /\ alive' = [alive EXCEPT ![n] = FALSE]
    /\ role' = [role EXCEPT ![n] = "ghost"]
    /\ ver' = [ver EXCEPT ![n] = 0]
    /\ flip' = [flip EXCEPT ![n] = NoFlip]
    /\ hi' = IF HoldsHi(n) /\ ~\E o \in Nodes \ {n} : HoldsHi(o) THEN save ELSE hi
    /\ UNCHANGED <<reg, uep, seen, refused, msgs, save, ticks, grantsUsed, losses, unlSeen>>

\* The Registry declares a node lost once its lease has lapsed. A lapsed node has stopped
\* simulating (the lease rule, NodeLifecycle and RegionLinkLoss), so only a crashed node is.
RegLost(n) ==
    LET r == [reg EXCEPT !.lost = @ \cup {n}] IN
    /\ ~alive[n] /\ n \notin reg.lost
    /\ \/ \* The target of a pending grant: the source keeps the group at a new epoch.
          /\ reg.grant # NoGrant /\ n = reg.grant.to
          /\ IF reg.owner \notin r.lost
                THEN /\ reg' = [r EXCEPT !.ep = reg.next, !.grant = NoGrant, !.next = @ + 1,
                                         !.rec = FALSE]
                     /\ Send(Dec(reg.owner, reg.owner, reg.next))
                ELSE /\ reg' = [r EXCEPT !.grant = NoGrant, !.rec = FALSE]
                     /\ UNCHANGED msgs
       \/ \* The source of a pending grant: decided like a frozen group.
          /\ reg.grant # NoGrant /\ n = reg.owner
          /\ CASE Arbiter = "grantee" -> /\ reg' = [r EXCEPT !.owner = reg.grant.to,
                                                             !.ep = reg.grant.ep,
                                                             !.grant = NoGrant]
                                         /\ Send(Dec(reg.grant.to, reg.grant.to, reg.grant.ep))
               [] Arbiter = "row"     -> /\ reg' = [r EXCEPT !.grant = NoGrant]
                                         /\ UNCHANGED msgs
               [] Arbiter = "probe"   -> /\ reg' = [r EXCEPT !.rec = TRUE]
                                         /\ Send(Probe)
       \/ /\ reg.grant = NoGrant \/ n \notin {reg.owner, reg.grant.to}
          /\ reg' = r
          /\ UNCHANGED msgs
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* Placement no longer wants the handover: the Registry withdraws the pending grant by probing its
\* target, as for a frozen group. "Started" commits the flip all the same; "not started" binds the
\* target and returns the group to the source at a new epoch, which ends the target's shadow.
RegWithdraw ==
    /\ Withdraw /\ Arbiter = "probe"
    /\ reg.grant # NoGrant /\ ~reg.rec
    /\ reg' = [reg EXCEPT !.rec = TRUE]
    /\ Send(Probe)
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The owner is lost and no grant is pending: another node takes the group and loads the newest
\* of what it has and the auto-save.
RegReassign ==
    LET others == Nodes \ reg.lost IN
    /\ reg.owner \in reg.lost /\ reg.grant = NoGrant
    /\ \E o \in others :
          /\ PreferPrevious /\ reg.prev \in others => o = reg.prev
          /\ SetOwner(o, reg.next, {})
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

-----------------------------------------------------------------------------
(* Offline units (SE-2880) *)

\* Placement unloads the group: no player is near it. The Registry asks the owner to park it.
RegUnload ==
    /\ OfflineUnits /\ reg.unl < MaxUnloads
    /\ reg.owner # Offline /\ reg.owner \notin reg.lost /\ reg.grant = NoGrant /\ reg.pend = 0
    /\ reg' = [reg EXCEPT !.unl = @ + 1, !.pend = reg.unl + 1]
    /\ Send(Msg("unload", Reg, reg.owner, reg.ep, 0, reg.unl + 1, NoNode, FALSE))
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* A player is back near the group (SE-2969): placement keeps it loaded and the Registry withdraws
\* the pending unload. It only stops asking. An unload still on the wire may park the owner later;
\* its offer is then for an unload that is no longer pending, which RegOnOffer refuses.
RegKeep ==
    /\ OfflineUnits /\ reg.pend # 0
    /\ reg' = [reg EXCEPT !.pend = 0]
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, msgs, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The owner parks the group: it stops simulating and holds the final state until the Registry
\* takes the group offline or refuses. An owner in a flip ignores the request.
OnUnload(m) ==
    LET n == m.to IN
    /\ m.type = "unload"
    /\ Simulating(n) /\ uep[n] = m.g /\ flip[n] = NoFlip /\ m.att > unlSeen[n]
    /\ role' = [role EXCEPT ![n] = "parked"]
    /\ flip' = [flip EXCEPT ![n] = [to |-> NoNode, g |-> 0, att |-> m.att, holds |-> 0,
                                     phase |-> "parked"]]
    /\ unlSeen' = [unlSeen EXCEPT ![n] = m.att]
    /\ UNCHANGED <<reg, alive, ver, uep, seen, refused, msgs, save, hi, ticks, grantsUsed,
                   losses, crashes>>

\* SE-3005: the owner that took the unload finds no grid of the group to park (the game closed them
\* after the park was let through, or its resume has not built them yet). It simulates on with nothing
\* saved and nothing offered; the unload is not acted on again. Only before ParkSave, so no offer of
\* this unload was sent. The group's end is the unit pass's (UnitLifecycle).
Unpark(n) ==
    /\ alive[n] /\ role[n] = "parked" /\ save < ver[n]
    /\ role' = [role EXCEPT ![n] = "sim"]
    /\ flip' = [flip EXCEPT ![n] = NoFlip]
    /\ UNCHANGED <<reg, alive, ver, uep, seen, refused, msgs, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The parked owner writes its final state as the group's auto-save.
\* Fetching the accounting clock can delay ParkSave. A failed read still saves the grids without profiles.
\* The parked version contains the plugins' per-grid state. Refusal leads to Stayed,
\* acceptance to Left, and a load delivers Arrived after rebuilding the grids.
ParkSave(n) ==
    /\ alive[n] /\ role[n] = "parked" /\ save < ver[n]
    /\ save' = ver[n]
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, msgs, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* With the final state saved, it offers the group, again until it has an answer.
Offer(n) ==
    LET m == Msg("offer", n, Reg, uep[n], ver[n], flip[n].att, NoNode, FALSE) IN
    /\ alive[n] /\ role[n] = "parked" /\ save >= ver[n]
    /\ m \notin msgs
    /\ Send(m)
    /\ UNCHANGED <<reg, alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* The Registry takes the group offline only from its owner at the row's epoch, for the pending
\* unload, with no grant pending and the final state saved. It refuses its owner otherwise (the owner
\* simulates on; the refused unload is no longer pending), and tells any other node who owns the
\* group now. An offer of an unload that is no longer pending is refused: the owner that sent it
\* may be simulating again.
RegOnOffer(m) ==
    /\ m.type = "offer" /\ m.to = Reg
    /\ IF reg.owner = m.from /\ reg.ep = m.g /\ m.from \notin reg.lost
          THEN IF reg.grant = NoGrant /\ reg.pend = m.att /\ save >= m.v
                  THEN /\ reg' = [reg EXCEPT !.owner = Offline, !.ep = reg.next, !.next = @ + 1,
                                              !.pend = 0]
                       /\ Send(Dec(m.from, Offline, reg.next))
                  ELSE /\ Send(Msg("refuse", Reg, m.from, m.g, 0, m.att, NoNode, FALSE))
                       /\ reg' = [reg EXCEPT !.pend = IF @ = m.att THEN 0 ELSE @]
          ELSE /\ Dec(m.from, reg.owner, reg.ep) \notin msgs
               /\ Send(Dec(m.from, reg.owner, reg.ep))
               /\ UNCHANGED reg
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* A refusal of this unload thaws the group.
OnRefuse(m) ==
    LET n == m.to IN
    /\ m.type = "refuse"
    /\ alive[n] /\ role[n] = "parked" /\ uep[n] = m.g /\ flip[n].att = m.att
    /\ role' = [role EXCEPT ![n] = "sim"]
    /\ flip' = [flip EXCEPT ![n] = NoFlip]
    /\ UNCHANGED <<reg, alive, ver, uep, seen, refused, msgs, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

\* Demand (an approach, a join) loads the offline group on a node: it starts from the auto-save.
RegLoad(t) ==
    /\ reg.owner = Offline /\ t \notin reg.lost
    /\ SetOwner(t, reg.next, {})
    /\ UNCHANGED <<alive, role, ver, uep, seen, refused, flip, save, hi, ticks, grantsUsed,
                   losses, crashes, unlSeen>>

-----------------------------------------------------------------------------

Init ==
    /\ reg = [owner |-> First, ep |-> 1, grant |-> NoGrant, next |-> 2, lost |-> {},
              rec |-> FALSE, prev |-> First, unl |-> 0, pend |-> 0]
    /\ alive = [n \in Nodes |-> TRUE]
    /\ role = [n \in Nodes |-> IF n = First THEN "sim" ELSE "ghost"]
    /\ ver = [n \in Nodes |-> 0]
    /\ uep = [n \in Nodes |-> IF n = First THEN 1 ELSE 0]
    /\ seen = [n \in Nodes |-> IF n = First THEN 1 ELSE 0]
    /\ refused = [n \in Nodes |-> 0]
    /\ flip = [n \in Nodes |-> NoFlip]
    /\ msgs = {}
    /\ unlSeen = [n \in Nodes |-> 0]
    /\ save = 0
    /\ hi = 0
    /\ ticks = 0 /\ grantsUsed = 0 /\ losses = 0 /\ crashes = 0

Deliver(m) ==
    \/ OnGrant(m) \/ OnDelta(m) \/ OnAnnounce(m) \/ OnAck(m) \/ OnEnd(m) \/ OnStarted(m)
    \/ HoldAnnounce(m) \/ OnHeld(m) \/ RefuseEnd(m)
    \/ OnProbe(m) \/ OnDecision(m) \/ OnGrantOver(m)
    \/ RegOnStarted(m) \/ RegOnQuery(m) \/ RegOnAnswer(m) \/ RegOnAbandon(m)
    \/ OnUnload(m) \/ OnRefuse(m) \/ RegOnOffer(m)

Next ==
    \/ \E m \in msgs : Deliver(m) \/ Lose(m)
    \/ \E n \in Nodes : \/ Tick(n) \/ AutoSave(n) \/ RegGrant(n)
                        \/ Announce(n) \/ AtT(n) \/ Unanswered(n) \/ Abandon(n) \/ Query(n)
                        \/ StopSave(n) \/ Report(n) \/ RegGrantOver(n)
                        \/ Crash(n) \/ RegLost(n)
                        \/ ParkSave(n) \/ Offer(n) \/ RegLoad(n) \/ Unpark(n)
    \/ RegResend \/ RegResendGrant \/ RegReprobe \/ RegReassign \/ RegWithdraw \/ RegUnload
    \/ RegKeep

Spec == Init /\ [][Next]_vars

\* Fairness on what the system keeps doing by itself: delivery, the source's flip loop, the
\* nodes' queries, the Registry's loss detection and resend. Ticks, saves, grants, losses and
\* crashes carry none.
FairSpec ==
    /\ Spec
    /\ WF_vars(\E m \in msgs : Deliver(m))
    /\ \A n \in Nodes : /\ WF_vars(Announce(n)) /\ WF_vars(AtT(n)) /\ WF_vars(Abandon(n))
                        /\ WF_vars(Query(n)) /\ WF_vars(RegLost(n))
                        /\ WF_vars(StopSave(n)) /\ WF_vars(Report(n))
                        /\ WF_vars(RegGrantOver(n))
                        /\ WF_vars(ParkSave(n)) /\ WF_vars(Offer(n))
    /\ WF_vars(RegResend) /\ WF_vars(RegResendGrant) /\ WF_vars(RegReprobe)
    /\ WF_vars(RegReassign)

NodeSymmetry == Permutations(Nodes \ {First})

-----------------------------------------------------------------------------
(* Properties *)

Roles == {"ghost", "shadow", "sim", "stopped", "parked"}

TypeOK ==
    /\ reg.owner \in Nodes \cup {Offline} /\ reg.ep \in Nat /\ reg.unl \in Nat /\ reg.pend \in Nat /\ reg.next \in Nat /\ reg.lost \subseteq Nodes
    /\ reg.grant \in [to : Nodes \cup {NoNode}, ep : Nat]
    /\ reg.rec \in BOOLEAN /\ reg.prev \in Nodes
    /\ alive \in [Nodes -> BOOLEAN]
    /\ role \in [Nodes -> Roles]
    /\ ver \in [Nodes -> Nat] /\ uep \in [Nodes -> Nat] /\ seen \in [Nodes -> Nat]
    /\ refused \in [Nodes -> Nat]
    /\ save \in Nat /\ hi \in Nat

\* S1. At most one node simulates the group.
OneSimulating == Cardinality({n \in Nodes : Simulating(n)}) <= 1

\* S2. A node simulates the group only while the Registry lets it: as the owner, or as the target
\* of the pending grant at that grant's epoch. A group the Registry gave to another is fenced.
SimAuthorized ==
    \A n \in Nodes : Simulating(n) =>
        \/ reg.owner = n
        \/ reg.grant.to = n /\ uep[n] = reg.grant.ep

\* S3. No node simulates at a grant epoch it promised the Registry to give up.
RefusalHolds == \A n \in Nodes : Simulating(n) => uep[n] # refused[n]

\* S4. The group never goes back to an older state than one that survives: the newest simulated
\* state, or after the loss of every node that held it, the newest auto-save.
NoLostUpdate == \A n \in Nodes : Simulating(n) => ver[n] >= hi

\* S5. An offline group is simulated by no node (SE-2880).
OfflineNone == reg.owner = Offline => ~\E n \in Nodes : Simulating(n)

\* S6. The group goes offline only for an unload that is still pending: one that placement
\* withdrew (RegKeep) or dropped for a grant never takes it offline (SE-2969).
OfflineAsked == [][reg.owner # Offline /\ reg'.owner = Offline => reg.pend # 0]_vars

\* L1. The group is simulated again and again, unless it is offline: no lost group, no group frozen
\* for good.
KeepsSimulating == []<>(reg.owner = Offline \/ \E n \in Nodes : Simulating(n))

\* L2. A source past T does not hold the final state for good.
StopResolves == \A n \in Nodes : role[n] = "stopped" ~> role[n] # "stopped"

\* L3. A grant is used or given back.
GrantSettles == reg.grant # NoGrant ~> reg.grant = NoGrant

\* L4. An owner does not hold a parked group for good: it goes offline or thaws (SE-2880).
ParkResolves == \A n \in Nodes : role[n] = "parked" ~> role[n] # "parked"

\* L5. A shadow does not outlive its grant for good (SE-2849): it starts, or goes back to a ghost.
ShadowEnds == \A n \in Nodes :
    role[n] = "shadow" /\ reg.grant.ep # uep[n] ~> role[n] # "shadow" \/ reg.grant.ep = uep[n]

=============================================================================
