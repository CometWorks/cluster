--------------------------- MODULE ClusterPhases ---------------------------
(***************************************************************************)
(* The cluster's phases (Bootstrapping, Serving, Draining, Down), its warm *)
(* and recovery start, the graceful and the emergency stop with the        *)
(* clean-shutdown marker, and what a restarted Gateway finds: the Registry *)
(* state as of its last flush. Nodes are reduced to their Registry row and *)
(* the units they simulate; a unit flip to its grant and its commit.       *)
(* README.md maps every variable and action to the documents and the code. *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Nodes,              \* regular nodes (model values)
    Units,              \* units (model values)
    NoNode,             \* model value: "no node"
    Managed,            \* TRUE: managed deployment (start generations from the Host). FALSE: plain
    MaxVersion,         \* how far a unit's content can advance
    MaxKills,           \* Gateway SIGKILLs (the unflushed Registry state is lost)
    MaxNodeCrashes,
    MaxHangs,           \* nodes that stop answering while their process lives
    MaxStops,           \* stop requests
    MaxStarts,          \* cluster starts after the first
    MaxGrants,          \* unit grants (the start of a flip)
    MaxSwaps,           \* Gateway swaps (SE-2104): the Gateway is replaced, the nodes run on
    DirtyCheck,         \* TRUE: main. FALSE: a marker with dirty entries counts as clean (SE-209)
    RespawnKeepsState,  \* TRUE: main. FALSE: a respawn on the same start generation clears the
                        \* marker (SE-208's kind)
    SwapFailRestores,   \* TRUE: main since SE-2418 (PR 348): a swap that fails after authorizing
                        \* the candidate puts the previous authorization back. FALSE: before it.
    Region,             \* the nodes of a region host (SE-2197), a subset of Nodes; {} for one host
    RegionDown,         \* TRUE: the region host never starts its nodes (down, unreachable, broken)
    RegionGrace         \* TRUE: main since SE-2663: a managed start serves without the region
                        \* host's nodes once its start grace has passed. FALSE: every slot had to.

VARIABLES
    reg,        \* Registry state in the Gateway's memory
    disk,       \* Registry state as of the last flush
    gwUp,       \* the Gateway process runs
    hb,         \* nodes that heartbeated since this Gateway process started (memory)
    up,         \* node process runs
    nep,        \* the epoch a node process registered with, 0 before it registers
    hung,       \* node processes that stopped answering
    live,       \* live[n][u]: unit epoch at which n simulates u, 0 if it does not
    ver,        \* ver[n][u]: content version of that copy
    goal,       \* what the operator or Quasar wants: "on", "off" (graceful stop), "kill"
    hostGen,    \* start generation the Host passes to the Gateway (managed)
    hostRecover,\* the Host authorized a stopped-fleet recovery for hostGen
    sw,         \* Gateway swap: the bundle the supervisor starts the Gateway from ("own": the
                \* deployment's, "cand": a candidate's), the gateway-swap.json marker, the global
                \* commands held frozen
    cnt,        \* failure and operator budgets used
    \* history, never read by an action's guard:
    topVer,     \* highest content version any node ever simulated
    granted,    \* <<u, unit epoch, node, node epoch>> of every owner the Registry gave a unit
    crashLost,  \* units that lost unsaved progress to a node crash or a forced kill
    killLost,   \* units whose live content a node discarded because a killed Gateway came back
                \* with older state
    rowLost,    \* units whose newest save a Gateway kill lost while no node held that content
    warmOK,     \* the last warm/recovery decision saw a clean marker on a Down cluster
    cleanDown   \* the cluster stopped clean and no new start generation consumed that yet

vars == <<reg, disk, gwUp, hb, up, nep, hung, live, ver, goal, sw, hostGen, hostRecover,
          cnt, topVer, granted, crashLost, killLost, rowLost, warmOK, cleanDown>>
nodeVars == <<up, nep, hung, live, ver>>
hist == <<topVer, granted, crashLost, killLost, rowLost, warmOK, cleanDown>>

NoGrant == [n |-> NoNode, ep |-> 0, e |-> 0]

\* A converted world: every unit parked with its save, which the conversion's marker names.
InitReg ==
    [phase |-> "Boot", startup |-> "Recovery", marker |-> "none", sgen |-> 1, grev |-> "none",
     node |-> [n \in Nodes |-> [st |-> "None", ep |-> 0]],
     shut |-> {},
     unit |-> [u \in Units |-> [n |-> NoNode, ep |-> 0, e |-> 0, nx |-> 1]],
     grant |-> [u \in Units |-> NoGrant],
     save |-> [u \in Units |-> [ver |-> 0, e |-> 0, drain |-> FALSE, named |-> TRUE]]]

Init ==
    /\ reg = InitReg /\ disk = InitReg /\ gwUp = TRUE /\ hb = {}
    /\ up = [n \in Nodes |-> FALSE] /\ nep = [n \in Nodes |-> 0] /\ hung = {}
    /\ live = [n \in Nodes |-> [u \in Units |-> 0]]
    /\ ver = [n \in Nodes |-> [u \in Units |-> 0]]
    /\ goal = "on" /\ hostGen = 1 /\ hostRecover = FALSE
    /\ sw = [bundle |-> "own", mark |-> FALSE, frozen |-> FALSE]
    /\ cnt = [kills |-> 0, crashes |-> 0, hangs |-> 0, stops |-> 0, starts |-> 0, grants |-> 0,
              exits |-> 0, swaps |-> 0]
    /\ topVer = [u \in Units |-> 0] /\ granted = {}
    /\ crashLost = {} /\ killLost = {} /\ rowLost = {} /\ warmOK = FALSE /\ cleanDown = FALSE

-----------------------------------------------------------------------------
\* Registry writes. GatewayRegistry.Persist marks the state dirty and the flush loop writes it
\* within PersistInterval (60 s); a commit point (Flush, Checkpoint) writes it before it answers.
\* A commit writes everything pending, so it also covers the writes before it.
Persist(r) == reg' = r /\ UNCHANGED disk
Commit(r) == reg' = r /\ disk' = r

Answers(n) == up[n] /\ n \notin hung
Registered(n) == Answers(n) /\ nep[n] > 0 /\ reg.node[n].ep = nep[n]
Simulating(n, u) == up[n] /\ live[n][u] > 0

\* UnitOwnership.UnitNodeLost: o (a row's owner or a grant's target) is no live incarnation. NoNode
\* is the parked unit of a converted world, which every rule here treats as an owner that is lost.
UnitLost(r, o) ==
    IF o.n = NoNode THEN TRUE
    ELSE r.node[o.n].ep # o.ep \/ r.node[o.n].st \in {"None", "Dead", "Empty"}

\* n simulates u as the Registry's owner at the row's epoch.
Owns(n, u) == reg.unit[u].n = n /\ reg.unit[u].ep = nep[n] /\ reg.unit[u].e = live[n][u]

\* Units of U whose copy on n is ahead of the saved one and held by no other node.
Ahead(n, U, r) ==
    {u \in U : /\ live[n][u] > 0
               /\ ver[n][u] > r.save[u].ver
               /\ \A m \in Nodes \ {n} : ~(live[m][u] > 0 /\ ver[m][u] >= ver[n][u])}

\* A node discards the last copy of content ahead of its save. After a Gateway kill that is the
\* kill's doing (the Registry forgot why the node holds it); before one, a node failure's.
Discarded(U) ==
    IF cnt.kills > 0
    THEN killLost' = killLost \cup U /\ UNCHANGED crashLost
    ELSE crashLost' = crashLost \cup U /\ UNCHANGED killLost

DropAll(n) == live' = [live EXCEPT ![n] = [u \in Units |-> 0]] /\ UNCHANGED ver

\* A save written while the stop drains (after ShutdownStarted) stands for that stop. A new save is
\* never the one a manifest names: that names an older save's stamp.
SaveOf(n, u) == [ver |-> ver[n][u], e |-> live[n][u], drain |-> reg.phase = "Draining", named |-> FALSE]

\* UnitStopsClean: u's save stands for the stop when it is at the row's epoch and was either written
\* while the stop drains (.drain) or is the save the manifest of the marker the last start consumed
\* names (.named, LastShutdown.Units).
Stands(r, u) == (r.save[u].drain \/ r.save[u].named) /\ r.save[u].e = r.unit[u].e

-----------------------------------------------------------------------------
\* Node processes

\* The executor spawns a wanted node. GatewayRegistry.NodePlan: slots are Wanted until a stop.
NodeStart(n) ==
    /\ gwUp /\ ~up[n] /\ goal = "on" /\ reg.phase \in {"Boot", "Serving"}
    /\ ~(RegionDown /\ n \in Region)
    /\ up' = [up EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<reg, disk, gwUp, hb, nep, hung, live, ver, goal, sw, hostGen, hostRecover,
                   cnt, hist>>

\* GatewayRegistry.RegisterNode, a commit point (#318). A plain Gateway leaves Bootstrapping at the
\* first registration.
NodeRegister(n) ==
    /\ gwUp /\ Answers(n) /\ nep[n] = 0
    /\ reg.phase \notin {"Draining", "Down"}
    /\ LET e == reg.node[n].ep + 1 IN
        /\ Commit([reg EXCEPT !.node[n] = [st |-> "Active", ep |-> e],
                               !.phase = IF ~Managed /\ @ = "Boot" THEN "Serving" ELSE @])
        /\ nep' = [nep EXCEPT ![n] = e]
    /\ hb' = hb \cup {n}
    /\ UNCHANGED <<gwUp, up, hung, live, ver, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GatewayRegistry.AdvanceManagedReadiness: every slot's node is registered, Active and proven
\* ready. SE-2663 (ManagedStartServes): a region host's nodes only until its start grace has
\* passed. The grace is time, which the model does not have, so it may have passed at any step;
\* one node that serves is still needed.
Ready(n) == Registered(n) /\ reg.node[n].st = "Active" /\ n \in hb
ManagedServing ==
    /\ gwUp /\ Managed /\ reg.phase = "Boot"
    /\ \A n \in Nodes : Ready(n) \/ (RegionGrace /\ n \in Region)
    /\ \E n \in Nodes \ Region : Ready(n)
    /\ Persist([reg EXCEPT !.phase = "Serving"])
    /\ UNCHANGED <<gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GatewayRegistry.Heartbeat, answered by the node's registration heartbeat. A row with another
\* epoch, or a Dead one, fences the node: it discards what it holds and exits (FenceForRejection).
\* A plain Gateway that is Bootstrapping turns Serving at the heartbeat of an Active node (SE-2354:
\* after a respawn its nodes keep running and do not register again).
Heartbeat(n) ==
    /\ gwUp /\ Answers(n) /\ nep[n] > 0
    /\ IF reg.node[n].ep # nep[n] \/ reg.node[n].st = "Dead"
       THEN /\ Discarded(Ahead(n, Units, reg))
            /\ up' = [up EXCEPT ![n] = FALSE]
            /\ nep' = [nep EXCEPT ![n] = 0]
            /\ DropAll(n)
            /\ UNCHANGED <<reg, disk, hb>>
       ELSE /\ n \notin hb
            /\ hb' = hb \cup {n}
            /\ IF ~Managed /\ reg.phase = "Boot" /\ reg.node[n].st = "Active"
               THEN Persist([reg EXCEPT !.phase = "Serving"])
               ELSE UNCHANGED <<reg, disk>>
            /\ UNCHANGED <<up, nep, live, ver, crashLost, killLost>>
    /\ UNCHANGED <<gwUp, hung, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, rowLost, warmOK, cleanDown>>

Simulate(n, u) ==
    /\ Answers(n) /\ Simulating(n, u) /\ ver[n][u] < MaxVersion
    /\ ver' = [ver EXCEPT ![n][u] = @ + 1]
    /\ topVer' = [topVer EXCEPT ![u] = IF ver[n][u] + 1 > @ THEN ver[n][u] + 1 ELSE @]
    /\ UNCHANGED <<reg, disk, gwUp, hb, up, nep, hung, live, goal, sw, hostGen,
                   hostRecover, cnt, granted, crashLost, killLost, rowLost, warmOK, cleanDown>>

\* UnitOwnership.SaveUnit: the owner's auto-save, committed before the answer (CommitUnitSave).
Save(n, u) ==
    /\ gwUp /\ Registered(n) /\ Simulating(n, u) /\ Owns(n, u)
    /\ ~UnitLost(reg, reg.unit[u])
    /\ reg.save[u] # SaveOf(n, u)
    /\ Commit([reg EXCEPT !.save[u] = SaveOf(n, u)])
    /\ UNCHANGED <<gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GhostGrids.FinalPass: a Closed owner takes the unit's final state, closes its grids and writes
\* it as the unit's save (SaveUnit, a commit point). The row stays the node's.
DrainFinal(n, u) ==
    /\ gwUp /\ Registered(n) /\ reg.node[n].st = "Closed"
    /\ Simulating(n, u) /\ Owns(n, u)
    /\ Commit([reg EXCEPT !.save[u] = SaveOf(n, u)])
    /\ live' = [live EXCEPT ![n][u] = 0]
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, ver, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GatewayRegistry.MarkEmpty, once FinalSavesWritten; the node exits. UnitsHoldingEmpty: no flip
\* into the node is pending and every unit it owns has its save from the row's epoch.
MarkEmpty(n) ==
    /\ gwUp /\ Registered(n) /\ reg.node[n].st = "Closed"
    /\ \A u \in Units :
        /\ live[n][u] = 0
        /\ ~(reg.grant[u].n = n /\ reg.grant[u].ep = nep[n])
        /\ reg.unit[u].n = n /\ reg.unit[u].ep = nep[n] => reg.save[u].e = reg.unit[u].e
    /\ Persist([reg EXCEPT !.node[n].st = "Empty"])
    /\ up' = [up EXCEPT ![n] = FALSE]
    /\ nep' = [nep EXCEPT ![n] = 0]
    /\ UNCHANGED <<gwUp, hb, hung, live, ver, goal, sw, hostGen, hostRecover, cnt, hist>>

Stop(n) ==
    /\ up' = [up EXCEPT ![n] = FALSE]
    /\ nep' = [nep EXCEPT ![n] = 0]
    /\ hung' = hung \ {n}
    /\ crashLost' = crashLost \cup Ahead(n, Units, reg)
    /\ DropAll(n)

NodeCrash(n) ==
    /\ up[n] /\ cnt.crashes < MaxNodeCrashes
    /\ cnt' = [cnt EXCEPT !.crashes = @ + 1]
    /\ Stop(n)
    /\ UNCHANGED <<reg, disk, gwUp, hb, goal, sw, hostGen, hostRecover,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

NodeHang(n) ==
    /\ up[n] /\ nep[n] > 0 /\ n \notin hung /\ cnt.hangs < MaxHangs
    /\ cnt' = [cnt EXCEPT !.hangs = @ + 1]
    /\ hung' = hung \cup {n}
    /\ UNCHANGED <<reg, disk, gwUp, hb, up, nep, live, ver, goal, sw, hostGen, hostRecover, hist>>

\* The executor kills a hung node (PlanKillOfHungNode) or a draining one at its force-drain
\* deadline (ForceDrainAt, set by BeginShutdown).
ForceKill(n) ==
    /\ gwUp /\ up[n]
    /\ \/ n \in hung
       \/ reg.phase = "Draining" /\ reg.node[n].st = "Closed" /\ reg.node[n].ep = nep[n]
    /\ Stop(n)
    /\ UNCHANGED <<reg, disk, gwUp, hb, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

-----------------------------------------------------------------------------
\* Units: the Registry's rows (UnitOwnership.cs). The flip between grant and commit, offline units,
\* merges and splits are the GhostFlip model's.

\* A restarted Registry expires nothing for one lease period (_expiryHoldUntil), and every node
\* that answers heartbeats within that period: see "Simplifications" in the README.
HoldOver == \A m \in Nodes : (Answers(m) /\ nep[m] > 0) => m \in hb

\* Grants whose target or owner is lost.
Lapsed(r) ==
    {u \in Units : r.grant[u] # NoGrant /\ (UnitLost(r, r.grant[u]) \/ UnitLost(r, r.unit[u]))}

\* ReconcileUnits on the grants of r: a lost target returns the unit to its live owner at a new
\* epoch; with the owner lost the grant just ends. A commit point (PersistOwnership) when it
\* changes a row. The owner's copy goes on at the new epoch.
ReconciledGrants(r) ==
    LET L == Lapsed(r)
        K == {u \in L : ~UnitLost(r, r.unit[u])}
    IN  /\ Commit([r EXCEPT
                !.unit = [u \in Units |->
                    IF u \in K THEN [r.unit[u] EXCEPT !.e = r.unit[u].nx, !.nx = r.unit[u].nx + 1]
                    ELSE r.unit[u]],
                !.grant = [u \in Units |-> IF u \in L THEN NoGrant ELSE @[u]]])
        /\ live' = [m \in Nodes |-> [u \in Units |->
                       IF u \in K /\ m = r.unit[u].n /\ live[m][u] = r.unit[u].e
                       THEN r.unit[u].nx ELSE live[m][u]]]
        /\ granted' = granted \cup {<<u, r.unit[u].nx, r.unit[u].n, r.unit[u].ep>> : u \in K}

\* GatewayRegistry.ExpireLeases: the incarnation is gone and its row turns Dead. Not a commit point
\* unless ReconcileUnits, in the same sweep, changes a grant.
Expire(n) ==
    /\ gwUp /\ HoldOver
    /\ reg.node[n].st \in {"Active", "Closed"}
    /\ ~up[n] \/ nep[n] # reg.node[n].ep
    /\ LET r == [reg EXCEPT !.node[n].st = "Dead"] IN
        IF Lapsed(r) = {}
        THEN Persist(r) /\ UNCHANGED <<live, granted>>
        ELSE ReconciledGrants(r)
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, ver, goal, sw, hostGen, hostRecover, cnt,
                   topVer, crashLost, killLost, rowLost, warmOK, cleanDown>>

\* ExpireLeases' later sweeps: a grant whose node was lost otherwise (a new epoch, Empty).
ReconcileUnits ==
    /\ gwUp /\ HoldOver /\ Lapsed(reg) # {}
    /\ ReconciledGrants(reg)
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, ver, goal, sw, hostGen, hostRecover, cnt,
                   topVer, crashLost, killLost, rowLost, warmOK, cleanDown>>

\* ReconcileUnits' reassignment (ReassignTarget picks n) of a lost owner's unit, a commit point, and
\* LoadUnit's first load of a parked unit (not held by the expiry hold). n loads the unit's save.
Reassign(u, n) ==
    /\ gwUp /\ reg.grant[u] = NoGrant
    /\ LET o == reg.unit[u] IN
        /\ UnitLost(reg, o)
        /\ o.n = NoNode \/ HoldOver
        /\ Registered(n) /\ reg.node[n].st = "Active"
        /\ Commit([reg EXCEPT !.unit[u] = [n |-> n, ep |-> nep[n], e |-> o.nx, nx |-> o.nx + 1]])
        /\ live' = [live EXCEPT ![n][u] = o.nx]
        /\ ver' = [ver EXCEPT ![n][u] = reg.save[u].ver]
        /\ granted' = granted \cup {<<u, o.nx, n, nep[n]>>}
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, goal, sw, hostGen, hostRecover, cnt,
                   topVer, crashLost, killLost, rowLost, warmOK, cleanDown>>

\* UnitOwnership.GrantUnit: placement grants the unit's next epoch to an Active node. A commit
\* point.
Grant(u, t) ==
    /\ gwUp /\ cnt.grants < MaxGrants /\ reg.grant[u] = NoGrant
    /\ LET o == reg.unit[u] IN
        /\ ~UnitLost(reg, o) /\ t # o.n
        /\ reg.node[t].st = "Active"
        /\ Commit([reg EXCEPT !.grant[u] = [n |-> t, ep |-> reg.node[t].ep, e |-> o.nx],
                              !.unit[u].nx = o.nx + 1])
    /\ cnt' = [cnt EXCEPT !.grants = @ + 1]
    /\ UNCHANGED <<gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, hist>>

\* UnitOwnership.Commit, from the target's report that it simulates at the grant's epoch
\* (OnUnitReport, a commit point): the target goes on from the owner's state, the owner drops it.
FlipCommit(u) ==
    /\ gwUp
    /\ LET o == reg.unit[u]
           g == reg.grant[u] IN
        /\ g # NoGrant /\ o.n # NoNode
        /\ ~UnitLost(reg, o) /\ Answers(o.n) /\ nep[o.n] = o.ep /\ live[o.n][u] = o.e
        /\ ~UnitLost(reg, g) /\ Answers(g.n) /\ nep[g.n] = g.ep
        /\ Commit([reg EXCEPT !.unit[u] = [n |-> g.n, ep |-> g.ep, e |-> g.e, nx |-> o.nx],
                              !.grant[u] = NoGrant])
        /\ live' = [live EXCEPT ![g.n][u] = g.e, ![o.n][u] = 0]
        /\ ver' = [ver EXCEPT ![g.n][u] = ver[o.n][u]]
        /\ granted' = granted \cup {<<u, g.e, g.n, g.ep>>}
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, goal, sw, hostGen, hostRecover, cnt,
                   topVer, crashLost, killLost, rowLost, warmOK, cleanDown>>

\* OnUnitReport, RegOnAbandon: the owner gives the grant back (out of announcements). A commit
\* point.
Abandon(u) ==
    /\ gwUp /\ reg.grant[u] # NoGrant
    /\ LET o == reg.unit[u] IN ~UnitLost(reg, o) /\ Answers(o.n) /\ nep[o.n] = o.ep
    /\ Commit([reg EXCEPT !.grant[u] = NoGrant])
    /\ UNCHANGED <<gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

-----------------------------------------------------------------------------
\* Stop

\* The operator or Quasar asks for a stop; an emergency stop can also follow a graceful one.
RequestStop(kind) ==
    /\ \/ goal = "on" /\ cnt.stops < MaxStops /\ cnt' = [cnt EXCEPT !.stops = @ + 1]
       \/ goal = "off" /\ kind = "kill" /\ UNCHANGED cnt
    /\ goal' = kind
    /\ UNCHANGED <<reg, disk, gwUp, hb, nodeVars, sw, hostGen, hostRecover, hist>>

\* GatewayRegistry.BeginShutdown. The requester asks again after a Gateway restart forgot the stop.
BeginShutdown ==
    /\ gwUp /\ goal \in {"off", "kill"} /\ reg.phase \in {"Boot", "Serving"}
    /\ LET closing == {n \in Nodes : reg.node[n].st \in {"Active", "Closed"}} IN
        Persist([reg EXCEPT
            !.phase = "Draining",
            !.shut = @ \cup closing,
            !.node = [n \in Nodes |->
                        IF n \in closing THEN [@[n] EXCEPT !.st = "Closed"] ELSE @[n]]])
    /\ UNCHANGED <<gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

AnyLive == \E n \in Nodes : reg.node[n].st \in {"Active", "Closed"}
\* UnitShutdownDirty: a unit whose save does not stand for the stop (UnitStopsClean): written at the
\* row's epoch while the stop drains, or named by the marker the last start consumed. A parked
\* unit's save always stands.
DirtyUnits ==
    {u \in Units : /\ reg.unit[u].n # NoNode
                   /\ ~Stands(reg, u)}
\* The waitable ones: their owner is live and can still write the save.
Waitable == {u \in DirtyUnits : ~UnitLost(reg, reg.unit[u])}
ShutdownReady ==
    /\ \A n \in reg.shut : reg.node[n].st \in {"Empty", "Dead"}
    /\ Waitable = {} \/ ~AnyLive

\* GatewayRegistry.CompleteShutdown, from ShutdownCluster (allowDirty on an emergency stop) or
\* CompleteStrandedShutdown. The marker and phase Down are written at once (Checkpoint).
CompleteShutdown ==
    /\ gwUp /\ reg.phase = "Draining"
    /\ goal = "kill" \/ ShutdownReady
    /\ LET dirty == DirtyUnits # {} \/ \E n \in reg.shut : reg.node[n].st # "Empty" IN
        /\ Commit([reg EXCEPT !.phase = "Down", !.marker = IF dirty THEN "dirty" ELSE "clean"])
        /\ cleanDown' = ~dirty
    /\ UNCHANGED <<gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, crashLost, killLost, rowLost, warmOK>>

-----------------------------------------------------------------------------
\* The Gateway process

\* The flush loop (FlushDue). A SIGTERM is this step followed by the process exit (FlushAndHold).
Flush ==
    /\ gwUp /\ reg # disk
    /\ disk' = reg
    /\ UNCHANGED <<reg, gwUp, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* SIGKILL, a crash or a power loss: what was not flushed is gone.
GatewayKill ==
    /\ gwUp /\ cnt.kills < MaxKills
    /\ cnt' = [cnt EXCEPT !.kills = @ + 1]
    /\ gwUp' = FALSE /\ reg' = disk /\ hb' = {}
    \* a save lost with no copy left that holds its content
    /\ rowLost' = rowLost \cup
           {u \in Units : /\ disk.save[u].ver < reg.save[u].ver
                          /\ \A n \in Nodes : ~(live[n][u] > 0 /\ ver[n][u] >= reg.save[u].ver)}
    /\ sw' = [sw EXCEPT !.frozen = FALSE]   \* the marker file stays
    /\ UNCHANGED <<disk, nodeVars, goal, hostGen, hostRecover,
                   topVer, granted, crashLost, killLost, warmOK, cleanDown>>

\* A Down Gateway is stopped by its host, once per stop of the cluster.
GatewayExit ==
    /\ gwUp /\ reg.phase = "Down" /\ cnt.exits <= cnt.starts
    /\ cnt' = [cnt EXCEPT !.exits = @ + 1]
    /\ gwUp' = FALSE /\ disk' = reg /\ hb' = {}
    /\ sw' = [sw EXCEPT !.frozen = FALSE]
    /\ UNCHANGED <<reg, nodeVars, goal, hostGen, hostRecover, hist>>

\* DirectGateway.RunGatewaySwap (SE-2104), from the freeze to the exit as one step: the commands at
\* the World Authority are settled and saved (not modeled), a candidate revision is authorized
\* (AuthorizeGatewayRevision, a commit point), gateway-swap.json is written, the Registry is
\* checkpointed and the process exits with 0; Dispose flushes what came in after the checkpoint.
\* Refused unless the World Authority serves, which it does not while Draining or Down. A plain
\* Gateway can be swapped too, without a revision. A swap that fails earlier changes nothing.
GatewaySwap(rev) ==
    /\ gwUp /\ ~sw.frozen /\ cnt.swaps < MaxSwaps
    /\ reg.phase \in {"Boot", "Serving"}
    /\ Managed \/ rev = "own"
    /\ Commit([reg EXCEPT !.grev = IF rev = "cand" THEN "cand" ELSE @])
    /\ gwUp' = FALSE /\ hb' = {}
    /\ sw' = [bundle |-> rev, mark |-> TRUE, frozen |-> FALSE]
    /\ cnt' = [cnt EXCEPT !.swaps = @ + 1]
    /\ UNCHANGED <<nodeVars, goal, hostGen, hostRecover, hist>>

\* A swap that fails after step 4 authorized the candidate (writing the marker, the reconnects, the
\* checkpoint throws): the Gateway thaws and keeps running its own bundle. Since SE-2418
\* AuthorizedExit restores the previous authorization (persisted and flushed); before, the
\* candidate stayed authorized.
GatewaySwapFails ==
    /\ gwUp /\ ~sw.frozen /\ cnt.swaps < MaxSwaps
    /\ reg.phase \in {"Boot", "Serving"}
    /\ Managed
    /\ Commit([reg EXCEPT !.grev = IF SwapFailRestores THEN reg.grev ELSE "cand"])
    /\ cnt' = [cnt EXCEPT !.swaps = @ + 1]
    /\ UNCHANGED <<gwUp, hb, sw, nodeVars, goal, hostGen, hostRecover, hist>>

\* ResumeGatewaySwap's thread: the World Authority and every Active regular node are linked again,
\* or the freeze limit ran out. The global commands thaw and the marker is deleted.
SwapThaw ==
    /\ gwUp /\ sw.frozen
    /\ sw' = [sw EXCEPT !.mark = FALSE, !.frozen = FALSE]
    /\ UNCHANGED <<reg, disk, gwUp, hb, nodeVars, goal, hostGen, hostRecover, cnt, hist>>

\* The candidate build refuses to take over or does not come up: the supervisor starts the
\* deployment's own build again (GatewaySwap.md).
SwapFallback ==
    /\ ~gwUp /\ sw.bundle = "cand"
    /\ sw' = [sw EXCEPT !.bundle = "own"]
    /\ UNCHANGED <<reg, disk, gwUp, hb, nodeVars, goal, hostGen, hostRecover, cnt, hist>>

\* IsWarmShutdown. Its unit part (UnitsMatchManifest) holds whenever the marker is clean:
\* ManifestStands shows that no save changes behind a clean marker.
IsWarm(m) == IF DirtyCheck THEN m = "clean" ELSE m # "none"

\* The marker is consumed: GatewayRegistry constructor (plain) and InitializeManagedDeployment. It
\* becomes LastShutdown, whose unit manifest names the saves that stood for that stop; they keep
\* standing for the next one (UnitStopsClean). ShutdownStarted is cleared, so no save stands for
\* having been written during the drain any more. With no marker a managed Gateway sets
\* LastShutdown to null and nothing is named. A plain one keeps the LastShutdown of the start before
\* (SE-2943), so the saves its manifest named still stand.
Consumed(d, kind) ==
    [d EXCEPT !.startup = kind, !.marker = "none", !.shut = {}, !.phase = "Boot", !.grev = "none",
              !.save = [u \in Units |->
                          [d.save[u] EXCEPT
                              !.drain = FALSE,
                              !.named = IF d.marker # "none" THEN Stands(d, u)
                                        ELSE IF Managed THEN FALSE
                                        ELSE d.save[u].named]]]

\* FenceManagedIncarnations: a stopped-fleet recovery voids every node. The unit rows stay; their
\* owners are lost now and ReconcileUnits reassigns them.
Fenced(d) ==
    [d EXCEPT !.node = [n \in Nodes |->
                          IF @[n].st = "None" THEN @[n] ELSE [@[n] EXCEPT !.st = "Dead"]]]

Respawn(d) == Managed /\ d.sgen = hostGen
\* InitializeManagedDeployment: the same generation from another bundle only if a swap
\* authorized it.
CanStart(d) ==
    \/ ~Managed
    \/ Respawn(d) /\ (sw.bundle = "own" \/ d.grev = "cand")
    \/ hostRecover
    \/ d.phase = "Down" /\ IsWarm(d.marker)

\* A plain Gateway restarted after a warm start before any node registered (a registration turns
\* it Serving and is a commit point): it keeps the warm decision (SE-2354).
PlainReplay(d) == ~Managed /\ d.phase = "Boot" /\ d.startup = "Warm"

\* What the Registry holds in memory after a start on d, and what it has written by then.
Boot(d) ==
    IF PlainReplay(d)
    THEN [mem |-> d, dsk |-> d]
    ELSE IF ~Managed \/ (Respawn(d) /\ ~RespawnKeepsState)
    THEN LET r == Consumed(d, IF IsWarm(d.marker) THEN "Warm" ELSE "Recovery") IN
         [mem |-> r, dsk |-> IF d.marker # "none" THEN r ELSE d]
    ELSE IF Respawn(d)
    THEN \* back on the deployment's own bundle (the swap back): the authorization is cleared
         LET r == IF sw.bundle = "own" THEN [d EXCEPT !.grev = "none"] ELSE d IN
         [mem |-> r, dsk |-> r]
    ELSE LET r == IF hostRecover
                  THEN [Consumed(Fenced(d), "Recovery") EXCEPT !.sgen = hostGen]
                  ELSE [Consumed(d, "Warm") EXCEPT !.sgen = hostGen] IN
         [mem |-> r, dsk |-> r]

GatewayStart ==
    /\ ~gwUp /\ CanStart(disk)
    /\ LET b == Boot(disk)
           decided == ~PlainReplay(disk) /\ (~Managed \/ ~Respawn(disk) \/ ~RespawnKeepsState) IN
        /\ reg' = b.mem /\ disk' = b.dsk
        /\ warmOK' = IF decided THEN disk.marker = "clean" /\ disk.phase = "Down" ELSE warmOK
        /\ cleanDown' = IF Managed /\ ~Respawn(disk) THEN FALSE ELSE cleanDown
    /\ gwUp' = TRUE /\ hb' = {}
    /\ sw' = [sw EXCEPT !.frozen = sw.mark]   \* ResumeGatewaySwap: frozen from the marker
    /\ UNCHANGED <<nodeVars, goal, hostGen, hostRecover, cnt, topVer, granted, crashLost, killLost,
                   rowLost>>

\* The operator or Quasar starts the stopped cluster again; a managed start gets a new generation.
HostStart ==
    /\ ~gwUp /\ goal # "on" /\ cnt.starts < MaxStarts
    /\ cnt' = [cnt EXCEPT !.starts = @ + 1]
    /\ goal' = "on"
    /\ hostGen' = IF Managed THEN hostGen + 1 ELSE hostGen
    /\ hostRecover' = FALSE
    /\ sw' = [sw EXCEPT !.bundle = "own"]   \* a new generation starts from its own bundle
    /\ UNCHANGED <<reg, disk, gwUp, hb, nodeVars, hist>>

\* The Registry refused the new generation (no clean Down). The Host stops every node and
\* authorizes a recovery start: "explicit stopped-fleet recovery". Quasar's side of this is SE-2324.
HostRecover ==
    /\ Managed /\ ~gwUp /\ goal = "on" /\ ~CanStart(disk)
    /\ hostRecover' = TRUE
    /\ up' = [n \in Nodes |-> FALSE] /\ nep' = [n \in Nodes |-> 0] /\ hung' = {}
    /\ live' = [n \in Nodes |-> [u \in Units |-> 0]]
    /\ crashLost' = crashLost \cup UNION {Ahead(n, Units, reg) : n \in Nodes}
    /\ UNCHANGED <<reg, disk, gwUp, hb, ver, goal, sw, hostGen, cnt,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

-----------------------------------------------------------------------------
Next ==
    \/ \E n \in Nodes :
        \/ NodeStart(n) \/ NodeRegister(n) \/ Heartbeat(n) \/ MarkEmpty(n)
        \/ NodeCrash(n) \/ NodeHang(n) \/ ForceKill(n) \/ Expire(n)
        \/ \E u \in Units : Reassign(u, n) \/ Grant(u, n) \/ Simulate(n, u) \/ Save(n, u)
                            \/ DrainFinal(n, u)
    \/ \E u \in Units : FlipCommit(u) \/ Abandon(u)
    \/ ReconcileUnits
    \/ ManagedServing \/ BeginShutdown \/ CompleteShutdown
    \/ RequestStop("off") \/ RequestStop("kill")
    \/ Flush \/ GatewayKill \/ GatewayExit \/ GatewayStart \/ HostStart \/ HostRecover
    \/ GatewaySwap("own") \/ GatewaySwap("cand") \/ GatewaySwapFails \/ SwapThaw \/ SwapFallback

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself. Crashes, hangs, kills, stop and start requests, grants
\* and their abandonment, simulation and periodic saves carry no fairness.
FairSpec ==
    /\ Spec
    /\ \A n \in Nodes :
        /\ WF_vars(NodeStart(n)) /\ WF_vars(NodeRegister(n)) /\ WF_vars(Heartbeat(n))
        /\ WF_vars(MarkEmpty(n)) /\ WF_vars(ForceKill(n)) /\ WF_vars(Expire(n))
        /\ \A u \in Units : WF_vars(Reassign(u, n)) /\ WF_vars(DrainFinal(n, u))
    /\ \A u \in Units : WF_vars(FlipCommit(u))
    /\ WF_vars(ReconcileUnits)
    /\ WF_vars(ManagedServing) /\ WF_vars(BeginShutdown) /\ WF_vars(CompleteShutdown)
    /\ WF_vars(GatewayStart) /\ WF_vars(HostRecover) /\ WF_vars(SwapThaw)

-----------------------------------------------------------------------------
NodeSymmetry == Permutations(Nodes)

RowOK(o) == o.n \in Nodes \cup {NoNode} /\ o.ep \in Nat /\ o.e \in Nat

RegOK(r) ==
    /\ r.phase \in {"Boot", "Serving", "Draining", "Down"}
    /\ r.startup \in {"Warm", "Recovery"}
    /\ r.marker \in {"none", "clean", "dirty"}
    /\ r.sgen \in Nat /\ r.grev \in {"none", "cand"}
    /\ \A n \in Nodes : r.node[n].st \in {"None", "Active", "Closed", "Empty", "Dead"}
                        /\ r.node[n].ep \in Nat
    /\ r.shut \subseteq Nodes
    /\ \A u \in Units :
        /\ RowOK(r.unit[u]) /\ r.unit[u].nx \in Nat /\ r.unit[u].e < r.unit[u].nx
        /\ RowOK(r.grant[u]) /\ (r.grant[u] # NoGrant => r.grant[u].e < r.unit[u].nx)
        /\ r.save[u].ver \in 0..MaxVersion /\ r.save[u].e <= r.unit[u].e
        /\ r.save[u].drain \in BOOLEAN /\ r.save[u].named \in BOOLEAN

TypeOK ==
    /\ RegOK(reg) /\ RegOK(disk)
    /\ gwUp \in BOOLEAN /\ hb \subseteq Nodes
    /\ up \in [Nodes -> BOOLEAN] /\ nep \in [Nodes -> Nat] /\ hung \subseteq Nodes
    /\ live \in [Nodes -> [Units -> Nat]] /\ ver \in [Nodes -> [Units -> 0..MaxVersion]]
    /\ goal \in {"on", "off", "kill"} /\ hostGen \in Nat /\ hostRecover \in BOOLEAN
    /\ sw \in [bundle : {"own", "cand"}, mark : BOOLEAN, frozen : BOOLEAN]
    /\ crashLost \subseteq Units /\ killLost \subseteq Units /\ rowLost \subseteq Units
    /\ warmOK \in BOOLEAN /\ cleanDown \in BOOLEAN

\* S1. At most one node simulates a unit.
OneSimulating ==
    \A u \in Units : \A n, m \in Nodes : Simulating(n, u) /\ Simulating(m, u) => n = m

\* S2. An epoch of a unit is given to one owner: the epoch tells two owners apart.
EpochUnique ==
    \A a, b \in granted : a[1] = b[1] /\ a[2] = b[2] => a = b

\* S3. The marker is on disk only with phase Down.
MarkerOnlyWhenDown ==
    /\ disk.marker # "none" => disk.phase = "Down"
    /\ reg.marker # "none" => reg.phase = "Down"

\* S4. Behind a clean marker nothing runs: no unit is simulated.
CleanMeansStopped ==
    reg.marker = "clean" => \A n \in Nodes, u \in Units : live[n][u] = 0

\* S4b. Behind a clean marker no flip is pending.
CleanMeansNoGrant ==
    reg.marker = "clean" => \A u \in Units : reg.grant[u] = NoGrant

\* S5. A clean stop loses nothing: every unit's save holds its newest content, except what a node
\* crash, a forced kill or a Gateway kill destroyed before.
CleanStopSavesAll ==
    reg.marker = "clean" =>
        \A u \in Units : reg.save[u].ver = topVer[u] \/ u \in crashLost \cup killLost \cup rowLost

\* S5b. Behind a clean marker every unit's save still stands for the stop: the manifest the marker
\* names matches (UnitsMatchManifest), so IsWarm needs no unit part.
ManifestStands ==
    \A r \in {reg, disk} :
        r.marker = "clean" =>
            \A u \in Units : r.unit[u].n # NoNode => Stands(r, u)

\* S6. A warm start is taken only from a clean marker on a Down cluster.
WarmNeedsCleanMarker == reg.startup = "Warm" => warmOK

\* S7 (managed). A clean Down stays provable until a new start generation consumes it: a Gateway
\* respawn, a kill or an exit in between does not lose the marker.
ProofKept == Managed /\ cleanDown => disk.marker = "clean" /\ disk.phase = "Down"

\* S8. A Gateway kill costs no unit its progress: a restarted Registry never makes a node discard
\* content newer than the unit's save.
KillLosesNothing == killLost = {}

\* S8b. A Gateway kill loses no unit save whose content no node holds any more.
KillKeepsSaves == rowLost = {}

\* What a start decides, without the saves the last stop's manifest keeps standing.
Decided(r) == [r EXCEPT !.save = [u \in Units |-> [@[u] EXCEPT !.drain = FALSE, !.named = FALSE]]]

\* S9. Starting twice on the same durable state gives the same Registry state: a Gateway killed
\* right after its start decides the same way again.
ReplayStable ==
    CanStart(disk) => Decided(Boot(Boot(disk).dsk).mem) = Decided(Boot(disk).mem)

\* The units whose save stands for the next stop (UnitStopsClean) for a reason the start decides.
Standing(r) ==
    {u \in Units : r.unit[u].n # NoNode /\ Stands(r, u)}

\* S9b. The same for the saves that stand: the second start keeps the manifest of the first.
ReplayKeepsStanding ==
    CanStart(disk) => Standing(Boot(Boot(disk).dsk).mem) = Standing(Boot(disk).mem)

\* GatewayRegistry.AdmissionOpen.
AdmissionOpen ==
    /\ gwUp
    /\ IF Managed
       THEN reg.phase = "Serving" /\ \E n \in Nodes : reg.node[n].st = "Active" /\ n \in hb
       ELSE reg.phase \notin {"Draining", "Down"}

\* S10. Clients are admitted only while the cluster serves (Degraded is Serving with reasons).
AdmitOnlyServing == AdmissionOpen => reg.phase = "Serving"

\* S11 (managed). The Gateway runs a candidate's bundle only with that revision authorized on
\* disk, so a kill does not strand it; back on its own bundle the authorization is gone.
SwapAuthorized ==
    Managed => /\ sw.bundle = "cand" => disk.grev = "cand"
               /\ gwUp /\ sw.bundle = "own" => reg.grev = "none"

\* S12. While gateway-swap.json exists, the Gateway is away or holds the global commands frozen.
SwapMarkerHeld == sw.mark => ~gwUp \/ sw.frozen

\* S13. No unit lost progress or a save. Holds only where nothing fails: it is checked with
\* Gateway swaps as the only disturbance, to show that a swap, also one during a flip, costs
\* nothing.
NoLoss == crashLost = {} /\ killLost = {} /\ rowLost = {}

\* GatewayRegistry.StandbyStops (SE-2155): the answer that ends a parked standby World Authority.
\* Not used by an action; SE-2324 builds on it.
StandbyStops == reg.phase \in {"Draining", "Down"}

\* L1. A requested stop reaches Down, unless the cluster is wanted again first.
StopReachesDown == (goal \in {"off", "kill"}) ~> (reg.phase = "Down" \/ goal = "on")

\* L2. A wanted cluster reaches Serving.
StartReachesServing == (goal = "on") ~> (reg.phase = "Serving" \/ goal # "on")

\* L3. A pending grant of a wanted cluster ends: the flip commits or the grant is reconciled.
GrantEnds ==
    \A u \in Units : (reg.grant[u] # NoGrant) ~> (reg.grant[u] = NoGrant \/ goal # "on")

\* L4. A unit of a wanted cluster is simulated again.
Recovers ==
    \A u \in Units : (goal = "on") ~> ((\E n \in Nodes : Simulating(n, u)) \/ goal # "on")

\* L5. A Gateway swap ends: the next Gateway process thaws the commands and deletes the marker.
SwapThaws == sw.mark ~> ~sw.mark

=============================================================================
