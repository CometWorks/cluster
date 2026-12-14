--------------------------- MODULE ClusterPhases ---------------------------
(***************************************************************************)
(* The cluster's phases (Bootstrapping, Serving, Draining, Down), its warm *)
(* and recovery start, the graceful and the emergency stop with the        *)
(* clean-shutdown marker, and what a restarted Gateway finds: the Registry *)
(* state as of its last flush. Nodes are reduced to their Registry row and *)
(* the copies they hold, a handover to Begin, Commit and Release.          *)
(* README.md maps every variable and action to the documents and the code. *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Nodes,              \* regular nodes (model values)
    Parts,              \* partitions (model values)
    NoNode,             \* model value: "no node"
    Managed,            \* TRUE: managed deployment (start generations from the Host). FALSE: plain Gateway
    MaxVersion,         \* how far a partition's content can advance
    MaxKills,           \* Gateway SIGKILLs (the unflushed Registry state is lost)
    MaxNodeCrashes,
    MaxHangs,           \* nodes that stop answering while their process lives
    MaxStops,           \* stop requests
    MaxStarts,          \* cluster starts after the first
    MaxHandovers,
    MaxSwaps,           \* Gateway swaps (SE-2104): the Gateway process is replaced while the nodes run
    DirtyCheck,         \* TRUE: main. FALSE: a marker with dirty entries counts as clean (SE-209's defect)
    RespawnKeepsState,  \* TRUE: main. FALSE: a respawn on the same start generation clears the marker (SE-208's kind)
    SwapFailRestores,   \* TRUE: main since SE-2418 (PR 348): a swap that fails after authorizing the
                        \* candidate puts the previous authorization back. FALSE: before it.
    Region,             \* the nodes of a region host (SE-2197), a subset of Nodes; {} for one host
    RegionDown,         \* TRUE: the region host never starts its nodes (down, unreachable, broken)
    RegionGrace         \* TRUE: main since SE-2663: a managed start serves without the region host's
                        \* nodes once its start grace has passed. FALSE: before it, every slot had to serve.

VARIABLES
    reg,        \* Registry state in the Gateway's memory
    disk,       \* Registry state as of the last flush
    gwUp,       \* the Gateway process runs
    flow,       \* partitions whose handover the Gateway is driving (memory)
    hb,         \* nodes that heartbeated since this Gateway process started (memory)
    up,         \* node process runs
    nep,        \* the epoch a node process registered with, 0 before it registers
    hung,       \* node processes that stopped answering
    live,       \* live[n][p]: generation at which n holds p, 0 if it does not
    ver,        \* ver[n][p]: content version of that copy
    frozen,     \* <<n, p>>: n's copy is frozen by a handover capture
    goal,       \* what the operator or Quasar wants: "on", "off" (graceful stop), "kill" (emergency stop)
    hostGen,    \* start generation the Host passes to the Gateway (managed)
    hostRecover,\* the Host authorized a stopped-fleet recovery for hostGen
    sw,         \* Gateway swap: the bundle the supervisor starts the Gateway from ("own": the deployment's,
                \* "cand": a candidate's), the gateway-swap.json marker, the global commands held frozen
    cnt,        \* failure and operator budgets used
    \* history, never read by an action's guard:
    topVer,     \* highest content version any node ever simulated
    granted,    \* <<p, generation, node, epoch>> of every ownership grant
    crashLost,  \* partitions that lost unsaved progress to a node crash or a forced kill
    killLost,   \* partitions whose live content a node discarded because a killed Gateway came back with older state
    rowLost,    \* partitions whose newest save row a Gateway kill lost while no node held that content
    warmOK,     \* the last warm/recovery decision saw a clean marker on a Down cluster
    cleanDown   \* the cluster stopped clean and no new start generation consumed that yet

vars == <<reg, disk, gwUp, flow, hb, up, nep, hung, live, ver, frozen, goal, sw, hostGen, hostRecover,
          cnt, topVer, granted, crashLost, killLost, rowLost, warmOK, cleanDown>>
nodeVars == <<up, nep, hung, live, ver, frozen>>
hist == <<topVer, granted, crashLost, killLost, rowLost, warmOK, cleanDown>>

NoHand == [st |-> "none", src |-> NoNode, tgt |-> NoNode, se |-> 0, te |-> 0, g |-> 0]
Unowned(g) == [n |-> NoNode, ep |-> 0, g |-> g]

InitReg ==
    [phase |-> "Boot", startup |-> "Recovery", marker |-> "none", sgen |-> 1, grev |-> "none",
     node |-> [n \in Nodes |-> [st |-> "None", ep |-> 0]],
     shut |-> {},
     owner |-> [p \in Parts |-> Unowned(0)],
     save |-> [p \in Parts |-> [ver |-> 0, final |-> FALSE]],
     hand |-> [p \in Parts |-> NoHand]]

Init ==
    /\ reg = InitReg /\ disk = InitReg /\ gwUp = TRUE
    /\ flow = {} /\ hb = {}
    /\ up = [n \in Nodes |-> FALSE] /\ nep = [n \in Nodes |-> 0] /\ hung = {}
    /\ live = [n \in Nodes |-> [p \in Parts |-> 0]]
    /\ ver = [n \in Nodes |-> [p \in Parts |-> 0]]
    /\ frozen = {}
    /\ goal = "on" /\ hostGen = 1 /\ hostRecover = FALSE
    /\ sw = [bundle |-> "own", mark |-> FALSE, frozen |-> FALSE]
    /\ cnt = [kills |-> 0, crashes |-> 0, hangs |-> 0, stops |-> 0, starts |-> 0, handovers |-> 0,
              exits |-> 0, swaps |-> 0]
    /\ topVer = [p \in Parts |-> 0] /\ granted = {}
    /\ crashLost = {} /\ killLost = {} /\ rowLost = {} /\ warmOK = FALSE /\ cleanDown = FALSE

-----------------------------------------------------------------------------
\* Registry writes. GatewayRegistry.Persist marks the state dirty and the flush loop writes it
\* within PersistInterval (60 s); a commit point (Flush, Checkpoint) writes it before it answers.
\* A commit writes everything pending, so it also covers the writes before it.
Persist(r) == reg' = r /\ UNCHANGED disk
Commit(r) == reg' = r /\ disk' = r

Answers(n) == up[n] /\ n \notin hung
Registered(n) == Answers(n) /\ nep[n] > 0 /\ reg.node[n].ep = nep[n]
Simulating(n, p) == up[n] /\ live[n][p] > 0 /\ <<n, p>> \notin frozen

\* Partitions of P whose copy on n is ahead of the catalogue r and held by no other node.
Lost(n, P, r) ==
    {p \in P : /\ live[n][p] > 0
               /\ ver[n][p] > r.save[p].ver
               /\ \A m \in Nodes \ {n} : ~(live[m][p] > 0 /\ ver[m][p] >= ver[n][p])}

\* A node discards the last copy of content ahead of the catalogue. After a Gateway kill that is
\* the kill's doing (the Registry forgot why the node holds it); before one, a node failure's.
Discarded(P) ==
    IF cnt.kills > 0
    THEN killLost' = killLost \cup P /\ UNCHANGED crashLost
    ELSE crashLost' = crashLost \cup P /\ UNCHANGED killLost

DropAll(n) ==
    /\ live' = [live EXCEPT ![n] = [p \in Parts |-> 0]]
    /\ frozen' = {x \in frozen : x[1] # n}
    /\ UNCHANGED ver

Drop(n, P) ==
    /\ live' = [live EXCEPT ![n] = [p \in Parts |-> IF p \in P THEN 0 ELSE @[p]]]
    /\ frozen' = {x \in frozen : ~(x[1] = n /\ x[2] \in P)}
    /\ UNCHANGED ver

-----------------------------------------------------------------------------
\* Node processes

\* The executor spawns a wanted node. GatewayRegistry.NodePlan: slots are Wanted until a stop.
NodeStart(n) ==
    /\ gwUp /\ ~up[n] /\ goal = "on" /\ reg.phase \in {"Boot", "Serving"}
    /\ ~(RegionDown /\ n \in Region)
    /\ up' = [up EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, nep, hung, live, ver, frozen, goal, sw, hostGen,
                   hostRecover, cnt, hist>>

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
    /\ UNCHANGED <<gwUp, flow, up, hung, live, ver, frozen, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GatewayRegistry.AdvanceManagedReadiness: every slot's node is registered, Active and proven ready.
\* SE-2663 (ManagedStartServes): a region host's nodes only until its start grace has passed. The grace is
\* time, which the model does not have, so it may have passed at any step; one node that serves is still needed.
Ready(n) == Registered(n) /\ reg.node[n].st = "Active" /\ n \in hb
ManagedServing ==
    /\ gwUp /\ Managed /\ reg.phase = "Boot"
    /\ \A n \in Nodes : Ready(n) \/ (RegionGrace /\ n \in Region)
    /\ \E n \in Nodes \ Region : Ready(n)
    /\ Persist([reg EXCEPT !.phase = "Serving"])
    /\ UNCHANGED <<gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GatewayRegistry.Heartbeat and the node's RegistryLoop. A row with another epoch, or a Dead one,
\* fences the node: it discards what it holds and exits. Otherwise the reply lists the node's rows,
\* and the node closes every partition it holds that is not in the list. A plain Gateway that is
\* Bootstrapping turns Serving at the heartbeat of an Active node (SE-2354: after a respawn its nodes
\* keep running and do not register again).
Heartbeat(n) ==
    /\ gwUp /\ Answers(n) /\ nep[n] > 0
    /\ IF reg.node[n].ep # nep[n] \/ reg.node[n].st = "Dead"
       THEN /\ Discarded(Lost(n, Parts, reg))
            /\ up' = [up EXCEPT ![n] = FALSE]
            /\ nep' = [nep EXCEPT ![n] = 0]
            /\ DropAll(n)
            /\ UNCHANGED <<reg, disk, hb>>
       ELSE LET gone == {p \in Parts :
                            /\ live[n][p] > 0
                            /\ ~(reg.owner[p].n = n /\ reg.owner[p].ep = nep[n])
                            \* the source of a committed handover keeps its copy for the release
                            /\ ~(p \in flow /\ reg.hand[p].st = "Committed" /\ reg.hand[p].src = n)}
            IN  /\ n \notin hb \/ gone # {}
                /\ Discarded(Lost(n, gone, reg))
                /\ Drop(n, gone)
                /\ hb' = hb \cup {n}
                /\ UNCHANGED <<up, nep>>
                /\ IF ~Managed /\ reg.phase = "Boot" /\ reg.node[n].st = "Active"
                   THEN Persist([reg EXCEPT !.phase = "Serving"])
                   ELSE UNCHANGED <<reg, disk>>
    /\ UNCHANGED <<gwUp, flow, hung, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, rowLost, warmOK, cleanDown>>

\* GatewayRegistry.ClaimPartition or ClaimRecoveries, a commit point (SE-2352), and the node's
\* recovery load of the newest catalogued save.
Claim(n, p) ==
    /\ gwUp /\ Registered(n) /\ reg.node[n].st = "Active" /\ live[n][p] = 0
    /\ LET o == reg.owner[p] IN
        /\ \/ o.n = NoNode
           \/ o.n # NoNode /\ (reg.node[o.n].ep # o.ep \/ reg.node[o.n].st \in {"Dead", "Empty"})
        /\ Commit([reg EXCEPT !.owner[p] = [n |-> n, ep |-> nep[n], g |-> o.g + 1]])
        /\ live' = [live EXCEPT ![n][p] = o.g + 1]
        /\ ver' = [ver EXCEPT ![n][p] = reg.save[p].ver]
        /\ granted' = granted \cup {<<p, o.g + 1, n, nep[n]>>}
    /\ UNCHANGED <<gwUp, flow, hb, up, nep, hung, frozen, goal, sw, hostGen, hostRecover, cnt,
                   topVer, crashLost, killLost, rowLost, warmOK, cleanDown>>

Simulate(n, p) ==
    /\ Answers(n) /\ Simulating(n, p) /\ ver[n][p] < MaxVersion
    /\ ver' = [ver EXCEPT ![n][p] = @ + 1]
    /\ topVer' = [topVer EXCEPT ![p] = IF ver[n][p] + 1 > @ THEN ver[n][p] + 1 ELSE @]
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, up, nep, hung, live, frozen, goal, sw, hostGen,
                   hostRecover, cnt, granted, crashLost, killLost, rowLost, warmOK, cleanDown>>

Owns(n, p) == reg.owner[p] = [n |-> n, ep |-> nep[n], g |-> live[n][p]]

\* GatewayRegistry.RegisterSave: a periodic save of the owner.
Save(n, p) ==
    /\ gwUp /\ Registered(n) /\ Simulating(n, p) /\ Owns(n, p)
    /\ ver[n][p] # reg.save[p].ver
    /\ Persist([reg EXCEPT !.save[p] = [ver |-> ver[n][p], final |-> FALSE]])
    /\ UNCHANGED <<gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* A Closed node registers the Final of a partition and releases it (drain finals, ReleasePartition,
\* a commit point: SE-2352).
DrainFinal(n, p) ==
    /\ gwUp /\ Registered(n) /\ reg.node[n].st = "Closed"
    /\ Simulating(n, p) /\ Owns(n, p)
    /\ Commit([reg EXCEPT !.save[p] = [ver |-> ver[n][p], final |-> TRUE],
                       !.owner[p] = Unowned(@.g + 1)])
    /\ Drop(n, {p})
    /\ UNCHANGED <<gwUp, flow, hb, up, nep, hung, goal, sw, hostGen, hostRecover, cnt, hist>>

\* GatewayRegistry.MarkEmpty; the node exits.
MarkEmpty(n) ==
    /\ gwUp /\ Registered(n) /\ reg.node[n].st = "Closed"
    /\ \A p \in Parts : live[n][p] = 0 /\ ~(reg.owner[p].n = n /\ reg.owner[p].ep = nep[n])
    /\ Persist([reg EXCEPT !.node[n].st = "Empty"])
    /\ up' = [up EXCEPT ![n] = FALSE]
    /\ nep' = [nep EXCEPT ![n] = 0]
    /\ UNCHANGED <<gwUp, flow, hb, hung, live, ver, frozen, goal, sw, hostGen, hostRecover, cnt, hist>>

Stop(n) ==
    /\ up' = [up EXCEPT ![n] = FALSE]
    /\ nep' = [nep EXCEPT ![n] = 0]
    /\ hung' = hung \ {n}
    /\ crashLost' = crashLost \cup Lost(n, Parts, reg)
    /\ DropAll(n)

NodeCrash(n) ==
    /\ up[n] /\ cnt.crashes < MaxNodeCrashes
    /\ cnt' = [cnt EXCEPT !.crashes = @ + 1]
    /\ Stop(n)
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, goal, sw, hostGen, hostRecover,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

NodeHang(n) ==
    /\ up[n] /\ nep[n] > 0 /\ n \notin hung /\ cnt.hangs < MaxHangs
    /\ cnt' = [cnt EXCEPT !.hangs = @ + 1]
    /\ hung' = hung \cup {n}
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, up, nep, live, ver, frozen, goal, sw, hostGen,
                   hostRecover, hist>>

\* The executor kills a hung node (PlanKillOfHungNode) or a draining one at its force-drain
\* deadline (ForceDrainAt, set by BeginShutdown).
ForceKill(n) ==
    /\ gwUp /\ up[n]
    /\ \/ n \in hung
       \/ reg.phase = "Draining" /\ reg.node[n].st = "Closed" /\ reg.node[n].ep = nep[n]
    /\ Stop(n)
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

-----------------------------------------------------------------------------
\* Leases. A restarted Registry expires nothing for one lease period (_expiryHoldUntil), and every
\* node that answers heartbeats within that period: see "Simplifications" in the README.
HoldOver == \A m \in Nodes : (Answers(m) /\ nep[m] > 0) => m \in hb

\* GatewayRegistry.ExpireLeases: the incarnation is gone, its row turns Dead, its partitions are released.
\* Not a commit point: no node acts on it, and the claim that hands the row out again commits it.
Expire(n) ==
    /\ gwUp /\ HoldOver
    /\ reg.node[n].st \in {"Active", "Closed"}
    /\ ~up[n] \/ nep[n] # reg.node[n].ep
    /\ Persist([reg EXCEPT
            !.node[n].st = "Dead",
            !.owner = [p \in Parts |->
                IF @[p].n = n /\ @[p].ep = reg.node[n].ep THEN Unowned(@[p].g + 1) ELSE @[p]]])
    /\ UNCHANGED <<gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* ExpireLeases, the partition lease: the owner answers but does not report the partition at the
\* row's generation, and no handover holds the row.
PartitionExpire(p) ==
    /\ gwUp /\ HoldOver
    /\ LET o == reg.owner[p] IN
        /\ o.n # NoNode
        /\ reg.node[o.n].ep = o.ep /\ reg.node[o.n].st \in {"Active", "Closed"}
        /\ Registered(o.n)
        /\ live[o.n][p] # o.g
        /\ reg.hand[p].st = "none"
        /\ Persist([reg EXCEPT !.owner[p] = Unowned(o.g + 1)])
    /\ UNCHANGED <<gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

-----------------------------------------------------------------------------
\* Handover, reduced from the Handover model: Begin (the source is frozen), Commit (the row moves and
\* the target's copy goes live), Release (the source drops its copy). Begin (SE-2353) and Commit (#318)
\* are commit points.

HBegin(p, t) ==
    /\ gwUp /\ cnt.handovers < MaxHandovers /\ p \notin flow /\ reg.hand[p].st = "none"
    /\ LET o == reg.owner[p] IN
        /\ o.n # NoNode /\ o.n # t
        /\ Registered(o.n) /\ o.ep = nep[o.n] /\ reg.node[o.n].st \in {"Active", "Closed"}
        /\ live[o.n][p] = o.g /\ <<o.n, p>> \notin frozen
        /\ Registered(t) /\ reg.node[t].st = "Active"
        /\ Commit([reg EXCEPT !.hand[p] = [st |-> "Begun", src |-> o.n, tgt |-> t,
                                        se |-> o.ep, te |-> nep[t], g |-> o.g]])
        /\ frozen' = frozen \cup {<<o.n, p>>}
    /\ flow' = flow \cup {p}
    /\ cnt' = [cnt EXCEPT !.handovers = @ + 1]
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, live, ver, goal, sw, hostGen, hostRecover, hist>>

CanCommit(p) ==
    LET h == reg.hand[p] IN
    /\ reg.owner[p] = [n |-> h.src, ep |-> h.se, g |-> h.g]
    /\ reg.node[h.src].ep = h.se /\ Answers(h.src) /\ nep[h.src] = h.se /\ <<h.src, p>> \in frozen
    /\ reg.node[h.tgt] = [st |-> "Active", ep |-> h.te] /\ Answers(h.tgt) /\ nep[h.tgt] = h.te

\* GatewayRegistry.Activate and Commit, then the target's commit.
HCommit(p) ==
    /\ gwUp /\ p \in flow /\ reg.hand[p].st = "Begun" /\ CanCommit(p)
    /\ LET h == reg.hand[p] IN
        /\ Commit([reg EXCEPT !.owner[p] = [n |-> h.tgt, ep |-> h.te, g |-> h.g + 1],
                              !.hand[p].st = "Committed"])
        /\ live' = [live EXCEPT ![h.tgt][p] = h.g + 1]
        /\ ver' = [ver EXCEPT ![h.tgt][p] = ver[h.src][p]]
        /\ granted' = granted \cup {<<p, h.g + 1, h.tgt, h.te>>}
    /\ UNCHANGED <<gwUp, flow, hb, up, nep, hung, frozen, goal, sw, hostGen, hostRecover, cnt,
                   topVer, crashLost, killLost, rowLost, warmOK, cleanDown>>

\* The source's release and FinalizeReconciliation.
HRelease(p) ==
    /\ gwUp /\ p \in flow /\ reg.hand[p].st = "Committed"
    /\ LET h == reg.hand[p] IN
        IF up[h.src] /\ nep[h.src] = h.se
        THEN Drop(h.src, {p}) /\ crashLost' = crashLost \cup Lost(h.src, {p}, reg)
        ELSE UNCHANGED <<live, ver, frozen, crashLost>>
    /\ Persist([reg EXCEPT !.hand[p] = NoHand])
    /\ flow' = flow \ {p}
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

\* The flow's abort path once the commit can no longer happen (a node closed, stopped or died).
HAbort(p) ==
    /\ gwUp /\ p \in flow /\ reg.hand[p].st = "Begun" /\ ~CanCommit(p)
    /\ frozen' = frozen \ {<<reg.hand[p].src, p>>}
    /\ Persist([reg EXCEPT !.hand[p] = NoHand])
    /\ flow' = flow \ {p}
    /\ UNCHANGED <<gwUp, hb, up, nep, hung, live, ver, goal, sw, hostGen, hostRecover, cnt, hist>>

\* DirectGateway.ReconcileHandover for a record no flow drives (after a Gateway restart).
\* DecideReconciliation: Wait while a recorded incarnation is alive and silent; a Begun record is
\* aborted while its source can still answer for the row, completed when only the target has the
\* copy, else given up; a Committed one is finished with the source's release.
Reconcile(p) ==
    /\ gwUp /\ p \notin flow /\ reg.hand[p].st # "none"
    /\ LET h == reg.hand[p]
           srcLive == reg.node[h.src].ep = h.se /\ reg.node[h.src].st \in {"Active", "Closed"}
           tgtLive == reg.node[h.tgt].ep = h.te /\ reg.node[h.tgt].st \in {"Active", "Closed"}
           srcHere == Answers(h.src) /\ nep[h.src] = h.se
           tgtHere == Answers(h.tgt) /\ nep[h.tgt] = h.te
           rowCurrent == reg.owner[p] = [n |-> h.src, ep |-> h.se, g |-> h.g]
           tgtHas == tgtHere /\ live[h.tgt][p] = h.g + 1
           viable == rowCurrent /\ (srcLive \/ (srcHere /\ <<h.src, p>> \in frozen))
           discard == IF tgtHas THEN {p} ELSE {}
       IN
        /\ ~(srcLive /\ ~srcHere) /\ ~(tgtLive /\ ~tgtHere)
        /\ IF h.st = "Committed"
           THEN /\ IF srcHere THEN Drop(h.src, {p}) ELSE UNCHANGED <<live, ver, frozen>>
                /\ Persist([reg EXCEPT !.hand[p] = NoHand])
                /\ Discarded(IF srcHere THEN Lost(h.src, {p}, reg) ELSE {})
           ELSE IF rowCurrent /\ ~viable /\ tgtHas
           THEN /\ Commit([reg EXCEPT !.owner[p] = [n |-> h.tgt, ep |-> h.te, g |-> h.g + 1],
                                      !.hand[p] = NoHand])
                /\ UNCHANGED <<live, ver, frozen, killLost, crashLost>>
           ELSE \* Abort or Recover: the target's copy is discarded, a reachable source thaws
                /\ Discarded({q \in discard : ver[h.tgt][q] > reg.save[q].ver
                                                /\ ~(srcHere /\ live[h.src][q] > 0)})
                /\ live' = [live EXCEPT ![h.tgt][p] = IF tgtHas THEN 0 ELSE @]
                /\ frozen' = frozen \ {<<h.src, p>>}
                /\ UNCHANGED ver
                /\ Persist([reg EXCEPT !.hand[p] = NoHand])
    /\ UNCHANGED <<gwUp, flow, hb, up, nep, hung, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, rowLost, warmOK, cleanDown>>

-----------------------------------------------------------------------------
\* Stop

\* The operator or Quasar asks for a stop; an emergency stop can also follow a graceful one.
RequestStop(kind) ==
    /\ \/ goal = "on" /\ cnt.stops < MaxStops /\ cnt' = [cnt EXCEPT !.stops = @ + 1]
       \/ goal = "off" /\ kind = "kill" /\ UNCHANGED cnt
    /\ goal' = kind
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, nodeVars, sw, hostGen, hostRecover, hist>>

\* GatewayRegistry.BeginShutdown. The requester asks again after a Gateway restart forgot the stop.
BeginShutdown ==
    /\ gwUp /\ goal \in {"off", "kill"} /\ reg.phase \in {"Boot", "Serving"}
    /\ LET closing == {n \in Nodes : reg.node[n].st \in {"Active", "Closed"}} IN
        Persist([reg EXCEPT
            !.phase = "Draining",
            !.shut = @ \cup closing,
            !.node = [n \in Nodes |-> IF n \in closing THEN [@[n] EXCEPT !.st = "Closed"] ELSE @[n]]])
    /\ UNCHANGED <<gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

AnyLive == \E n \in Nodes : reg.node[n].st \in {"Active", "Closed"}
\* ShutdownDirtyState: an owned partition whose newest catalogued save is not a Final.
DirtyParts == {p \in Parts : reg.owner[p].n # NoNode /\ ~reg.save[p].final}
OwnedByDead(p) ==
    LET o == reg.owner[p] IN
    o.n # NoNode /\ reg.node[o.n].ep = o.ep /\ reg.node[o.n].st = "Dead"
Waitable == {p \in DirtyParts : ~OwnedByDead(p)}
ShutdownReady ==
    /\ \A n \in reg.shut : reg.node[n].st \in {"Empty", "Dead"}
    /\ Waitable = {} \/ ~AnyLive

\* GatewayRegistry.CompleteShutdown, from ShutdownCluster (allowDirty on an emergency stop) or
\* CompleteStrandedShutdown. The marker and phase Down are written at once (Checkpoint).
CompleteShutdown ==
    /\ gwUp /\ reg.phase = "Draining"
    /\ goal = "kill" \/ ShutdownReady
    /\ LET dirty == DirtyParts # {} \/ \E n \in reg.shut : reg.node[n].st # "Empty" IN
        /\ Commit([reg EXCEPT !.phase = "Down", !.marker = IF dirty THEN "dirty" ELSE "clean"])
        /\ cleanDown' = ~dirty
    /\ UNCHANGED <<gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt,
                   topVer, granted, crashLost, killLost, rowLost, warmOK>>

-----------------------------------------------------------------------------
\* The Gateway process

\* The flush loop (FlushDue). A SIGTERM is this step followed by the process exit (FlushAndHold).
Flush ==
    /\ gwUp /\ reg # disk
    /\ disk' = reg
    /\ UNCHANGED <<reg, gwUp, flow, hb, nodeVars, goal, sw, hostGen, hostRecover, cnt, hist>>

\* SIGKILL, a crash or a power loss: what was not flushed is gone.
GatewayKill ==
    /\ gwUp /\ cnt.kills < MaxKills
    /\ cnt' = [cnt EXCEPT !.kills = @ + 1]
    /\ gwUp' = FALSE /\ reg' = disk /\ flow' = {} /\ hb' = {}
    \* a save row lost with no copy left that holds its content (a drained node's Final)
    /\ rowLost' = rowLost \cup
           {p \in Parts : /\ disk.save[p].ver < reg.save[p].ver
                          /\ \A n \in Nodes : ~(live[n][p] > 0 /\ ver[n][p] >= reg.save[p].ver)}
    /\ sw' = [sw EXCEPT !.frozen = FALSE]   \* the marker file stays
    /\ UNCHANGED <<disk, nodeVars, goal, hostGen, hostRecover,
                   topVer, granted, crashLost, killLost, warmOK, cleanDown>>

\* A Down Gateway is stopped by its host, once per stop of the cluster.
GatewayExit ==
    /\ gwUp /\ reg.phase = "Down" /\ cnt.exits <= cnt.starts
    /\ cnt' = [cnt EXCEPT !.exits = @ + 1]
    /\ gwUp' = FALSE /\ disk' = reg /\ flow' = {} /\ hb' = {}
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
    /\ gwUp' = FALSE /\ flow' = {} /\ hb' = {}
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
    /\ UNCHANGED <<gwUp, flow, hb, sw, nodeVars, goal, hostGen, hostRecover, hist>>

\* ResumeGatewaySwap's thread: the World Authority and every Active regular node are linked again,
\* or the freeze limit ran out. The global commands thaw and the marker is deleted.
SwapThaw ==
    /\ gwUp /\ sw.frozen
    /\ sw' = [sw EXCEPT !.mark = FALSE, !.frozen = FALSE]
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, nodeVars, goal, hostGen, hostRecover, cnt, hist>>

\* The candidate build refuses to take over or does not come up: the supervisor starts the
\* deployment's own build again (GatewaySwap.md).
SwapFallback ==
    /\ ~gwUp /\ sw.bundle = "cand"
    /\ sw' = [sw EXCEPT !.bundle = "own"]
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, nodeVars, goal, hostGen, hostRecover, cnt, hist>>

IsWarm(m) == IF DirtyCheck THEN m = "clean" ELSE m # "none"

\* The marker is consumed: GatewayRegistry constructor (plain) and InitializeManagedDeployment.
Consumed(d, kind) ==
    [d EXCEPT !.startup = kind, !.marker = "none", !.shut = {}, !.phase = "Boot", !.grev = "none"]

\* FenceManagedIncarnations: a stopped-fleet recovery voids every node, row and open handover.
Fenced(d) ==
    [d EXCEPT
        !.node = [n \in Nodes |-> IF @[n].st = "None" THEN @[n] ELSE [@[n] EXCEPT !.st = "Dead"]],
        !.owner = [p \in Parts |-> Unowned(@[p].g + 1)],
        !.hand = [p \in Parts |-> NoHand]]

Respawn(d) == Managed /\ d.sgen = hostGen
\* InitializeManagedDeployment: the same generation from another bundle only if a swap authorized it.
CanStart(d) ==
    \/ ~Managed
    \/ Respawn(d) /\ (sw.bundle = "own" \/ d.grev = "cand")
    \/ hostRecover
    \/ d.phase = "Down" /\ IsWarm(d.marker)

\* A plain Gateway restarted after a warm start before any node registered (a registration turns it
\* Serving and is a commit point): it keeps the warm decision (SE-2354).
PlainReplay(d) == ~Managed /\ d.phase = "Boot" /\ d.startup = "Warm"

\* What the Registry holds in memory after a start on d, and what it has written by then.
Boot(d) ==
    IF PlainReplay(d)
    THEN [mem |-> d, dsk |-> d]
    ELSE IF ~Managed \/ (Respawn(d) /\ ~RespawnKeepsState)
    THEN LET r == Consumed(d, IF IsWarm(d.marker) THEN "Warm" ELSE "Recovery") IN
         [mem |-> r, dsk |-> IF d.marker # "none" THEN r ELSE d]
    ELSE IF Respawn(d)
    THEN \* back on the deployment's own bundle (the swap back): the authorization is cleared, at once
         LET r == IF sw.bundle = "own" THEN [d EXCEPT !.grev = "none"] ELSE d IN [mem |-> r, dsk |-> r]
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
    /\ gwUp' = TRUE /\ flow' = {} /\ hb' = {}
    /\ sw' = [sw EXCEPT !.frozen = sw.mark]   \* ResumeGatewaySwap: frozen from the marker
    /\ UNCHANGED <<nodeVars, goal, hostGen, hostRecover, cnt, topVer, granted, crashLost, killLost, rowLost>>

\* The operator or Quasar starts the stopped cluster again; a managed start gets a new generation.
HostStart ==
    /\ ~gwUp /\ goal # "on" /\ cnt.starts < MaxStarts
    /\ cnt' = [cnt EXCEPT !.starts = @ + 1]
    /\ goal' = "on"
    /\ hostGen' = IF Managed THEN hostGen + 1 ELSE hostGen
    /\ hostRecover' = FALSE
    /\ sw' = [sw EXCEPT !.bundle = "own"]   \* a new generation starts from its deployment's own bundle
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, nodeVars, hist>>

\* The Registry refused the new generation (no clean Down). The Host stops every node and
\* authorizes a recovery start: "explicit stopped-fleet recovery". Quasar's side of this is SE-2324.
HostRecover ==
    /\ Managed /\ ~gwUp /\ goal = "on" /\ ~CanStart(disk)
    /\ hostRecover' = TRUE
    /\ up' = [n \in Nodes |-> FALSE] /\ nep' = [n \in Nodes |-> 0] /\ hung' = {}
    /\ live' = [n \in Nodes |-> [p \in Parts |-> 0]] /\ frozen' = {}
    /\ crashLost' = crashLost \cup UNION {Lost(n, Parts, reg) : n \in Nodes}
    /\ UNCHANGED <<reg, disk, gwUp, flow, hb, ver, goal, sw, hostGen, cnt,
                   topVer, granted, killLost, rowLost, warmOK, cleanDown>>

-----------------------------------------------------------------------------
Next ==
    \/ \E n \in Nodes :
        \/ NodeStart(n) \/ NodeRegister(n) \/ Heartbeat(n) \/ MarkEmpty(n)
        \/ NodeCrash(n) \/ NodeHang(n) \/ ForceKill(n) \/ Expire(n)
        \/ \E p \in Parts : Claim(n, p) \/ Simulate(n, p) \/ Save(n, p) \/ DrainFinal(n, p)
                            \/ HBegin(p, n)
    \/ \E p \in Parts : PartitionExpire(p) \/ HCommit(p) \/ HRelease(p) \/ HAbort(p) \/ Reconcile(p)
    \/ ManagedServing \/ BeginShutdown \/ CompleteShutdown
    \/ RequestStop("off") \/ RequestStop("kill")
    \/ Flush \/ GatewayKill \/ GatewayExit \/ GatewayStart \/ HostStart \/ HostRecover
    \/ GatewaySwap("own") \/ GatewaySwap("cand") \/ GatewaySwapFails \/ SwapThaw \/ SwapFallback

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself. Crashes, hangs, kills, stop and start requests, handover
\* starts, simulation and periodic saves carry no fairness.
FairSpec ==
    /\ Spec
    /\ \A n \in Nodes :
        /\ WF_vars(NodeStart(n)) /\ WF_vars(NodeRegister(n)) /\ WF_vars(Heartbeat(n))
        /\ WF_vars(MarkEmpty(n)) /\ WF_vars(ForceKill(n)) /\ WF_vars(Expire(n))
        /\ \A p \in Parts : WF_vars(Claim(n, p)) /\ WF_vars(DrainFinal(n, p))
    /\ \A p \in Parts :
        /\ WF_vars(PartitionExpire(p)) /\ WF_vars(HCommit(p)) /\ WF_vars(HRelease(p))
        /\ WF_vars(HAbort(p)) /\ WF_vars(Reconcile(p))
    /\ WF_vars(ManagedServing) /\ WF_vars(BeginShutdown) /\ WF_vars(CompleteShutdown)
    /\ WF_vars(GatewayStart) /\ WF_vars(HostRecover) /\ WF_vars(SwapThaw)

-----------------------------------------------------------------------------
NodeSymmetry == Permutations(Nodes)

RegOK(r) ==
    /\ r.phase \in {"Boot", "Serving", "Draining", "Down"}
    /\ r.startup \in {"Warm", "Recovery"}
    /\ r.marker \in {"none", "clean", "dirty"}
    /\ r.sgen \in Nat /\ r.grev \in {"none", "cand"}
    /\ \A n \in Nodes : r.node[n].st \in {"None", "Active", "Closed", "Empty", "Dead"}
                        /\ r.node[n].ep \in Nat
    /\ r.shut \subseteq Nodes
    /\ \A p \in Parts :
        /\ r.owner[p].n \in Nodes \cup {NoNode} /\ r.owner[p].g \in Nat
        /\ r.save[p].ver \in 0..MaxVersion /\ r.save[p].final \in BOOLEAN
        /\ r.hand[p].st \in {"none", "Begun", "Committed"}

TypeOK ==
    /\ RegOK(reg) /\ RegOK(disk)
    /\ gwUp \in BOOLEAN /\ flow \subseteq Parts /\ hb \subseteq Nodes
    /\ up \in [Nodes -> BOOLEAN] /\ nep \in [Nodes -> Nat] /\ hung \subseteq Nodes
    /\ live \in [Nodes -> [Parts -> Nat]] /\ ver \in [Nodes -> [Parts -> 0..MaxVersion]]
    /\ frozen \subseteq Nodes \X Parts
    /\ goal \in {"on", "off", "kill"} /\ hostGen \in Nat /\ hostRecover \in BOOLEAN
    /\ sw \in [bundle : {"own", "cand"}, mark : BOOLEAN, frozen : BOOLEAN]
    /\ crashLost \subseteq Parts /\ killLost \subseteq Parts /\ rowLost \subseteq Parts
    /\ warmOK \in BOOLEAN /\ cleanDown \in BOOLEAN

\* S1. At most one node simulates a partition.
OneSimulating ==
    \A p \in Parts : \A n, m \in Nodes : Simulating(n, p) /\ Simulating(m, p) => n = m

\* S2. A generation of a partition is granted once: the generation tells two owners apart.
GenerationUnique ==
    \A a, b \in granted : a[1] = b[1] /\ a[2] = b[2] => a = b

\* S3. The marker is on disk only with phase Down.
MarkerOnlyWhenDown ==
    /\ disk.marker # "none" => disk.phase = "Down"
    /\ reg.marker # "none" => reg.phase = "Down"

\* S4. Behind a clean marker nothing runs: no copy is live or frozen.
CleanMeansStopped ==
    reg.marker = "clean" =>
        /\ \A n \in Nodes, p \in Parts : live[n][p] = 0
        /\ frozen = {}

\* S4b. Behind a clean marker no handover record is open. CompleteShutdown does not look at the
\* records, so this one does not hold: see the README.
CleanMeansNoHandover ==
    reg.marker = "clean" => \A p \in Parts : reg.hand[p].st = "none"

\* S5. A clean stop loses nothing: the catalogue holds the newest content of every partition,
\* except what a node crash, a forced kill or a Gateway kill destroyed before.
CleanStopSavesAll ==
    reg.marker = "clean" =>
        \A p \in Parts : reg.save[p].ver = topVer[p] \/ p \in crashLost \cup killLost \cup rowLost

\* S6. A warm start is taken only from a clean marker on a Down cluster.
WarmNeedsCleanMarker == reg.startup = "Warm" => warmOK

\* S7 (managed). A clean Down stays provable until a new start generation consumes it: a Gateway
\* respawn, a kill or an exit in between does not lose the marker.
ProofKept == Managed /\ cleanDown => disk.marker = "clean" /\ disk.phase = "Down"

\* S8. A Gateway kill costs no partition its progress: a restarted Registry never makes a node
\* discard content newer than the catalogue. On main this is the accepted trade (StateDurability.md).
KillLosesNothing == killLost = {}

\* S8b. A Gateway kill loses no save row whose content no node holds any more (a drained node's
\* Final, the last save of a crashed node).
KillKeepsCatalogue == rowLost = {}

\* S9. Starting twice on the same durable state gives the same Registry state: a Gateway killed
\* right after its start decides the same way again.
ReplayStable ==
    CanStart(disk) => Boot(Boot(disk).dsk).mem = Boot(disk).mem

\* GatewayRegistry.AdmissionOpen.
AdmissionOpen ==
    /\ gwUp
    /\ IF Managed
       THEN reg.phase = "Serving" /\ \E n \in Nodes : reg.node[n].st = "Active" /\ n \in hb
       ELSE reg.phase \notin {"Draining", "Down"}

\* S10. Clients are admitted only while the cluster serves (Degraded is Serving with reasons).
AdmitOnlyServing == AdmissionOpen => reg.phase = "Serving"

\* S11 (managed). The Gateway runs a candidate's bundle only with that revision authorized on disk,
\* so a kill does not strand it; back on its own bundle the authorization is gone.
SwapAuthorized ==
    Managed => /\ sw.bundle = "cand" => disk.grev = "cand"
               /\ gwUp /\ sw.bundle = "own" => reg.grev = "none"

\* S13. No partition lost progress or a save row. Holds only where nothing fails: it is checked with
\* Gateway swaps as the only disturbance, to show that a swap, also one in the middle of a handover,
\* costs nothing.
NoLoss == crashLost = {} /\ killLost = {} /\ rowLost = {}

\* S12. While gateway-swap.json exists, the Gateway is away or holds the global commands frozen.
SwapMarkerHeld == sw.mark => ~gwUp \/ sw.frozen

\* GatewayRegistry.StandbyStops (SE-2155): the answer that ends a parked standby World Authority.
\* Not used by an action; SE-2324 builds on it.
StandbyStops == reg.phase \in {"Draining", "Down"}

\* L1. A requested stop reaches Down, unless the cluster is wanted again first.
StopReachesDown == (goal \in {"off", "kill"}) ~> (reg.phase = "Down" \/ goal = "on")

\* L2. A wanted cluster reaches Serving.
StartReachesServing == (goal = "on") ~> (reg.phase = "Serving" \/ goal # "on")

\* L3. A copy frozen by a handover is thawed, released or closed.
Unfreezes == \A n \in Nodes, p \in Parts : (<<n, p>> \in frozen) ~> (<<n, p>> \notin frozen)

\* L4. A partition of a wanted cluster is simulated again.
Recovers ==
    \A p \in Parts : (goal = "on") ~> ((\E n \in Nodes : Simulating(n, p)) \/ goal # "on")

\* L5. A Gateway swap ends: the next Gateway process thaws the commands and deletes the marker.
SwapThaws == sw.mark ~> ~sw.mark

=============================================================================
