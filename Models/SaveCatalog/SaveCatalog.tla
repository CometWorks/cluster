---------------------------- MODULE SaveCatalog ----------------------------
(***************************************************************************)
(* The save catalog of the Gateway registry: registration of partition     *)
(* saves with its write fence, the lineage of splits, merges and member    *)
(* transfers, the covering set a recovery loads, and retention.            *)
(* README.md maps every variable and action to the documents and the code. *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, Sequences, TLC

CONSTANTS
    Nodes,          \* model values: the regular nodes, each on its own host
    Ents,           \* model values: top-level entities
    None,           \* model value: no node
    InitA, InitB,   \* members of partitions 1 and 2 at the start (InitB = {}: one partition)
    MaxPart,        \* partition ids are 1..MaxPart
    MaxTime,        \* largest cluster time a clock reaches
    KeepN,          \* retentionKeepN (3 in the code; 1 makes retention bite in a small model)
    MaxSaves,       \* captures (periodic saves and handover tees together)
    MaxSplits, MaxMerges, MaxTransfers,     \* lineage operations of each kind
    MaxHandovers,   \* committed handovers
    MaxNodeCrashes, \* a node process dies; its files stay
    MaxFalseDeaths, \* the registry declares a running node dead (a zombie until it notices)
    MaxHostLosses,  \* a host is lost with its node and every save file on it
    MaxGwLosses,    \* an unclean Gateway stop forgets the newest save row of a partition
    Replication,    \* TRUE: the newest save of a partition is copied to a second holder
    ClockSkew,      \* TRUE: every node has its own cluster clock. FALSE: one clock
    ClockTies,      \* TRUE: two stamps can be equal. FALSE: every stamp moves the clock on
    GenCuts,        \* TRUE: the fix of SE-2332, the cover is cut by generations.
                    \* FALSE: main, by cluster time
    Bodies,         \* the entities of Ents that are player bodies: they can die
    MaxDestroys,    \* grids closed by something other than the cluster (Hangar, grinder, delete)
    MaxDeaths,      \* bodies that die: out of the census, not saved, not closed
    MaxDrains,      \* a drain's release of a memberless partition
    DeadBodyCounts, \* TRUE: the fix of SE-2458, a dead body does not keep a partition its
                    \* last member left from its empty Final. FALSE: main
    FrozenStoreRefused  \* TRUE: nothing destroys a grid of a partition frozen for a handover
                    \* (SE-2466). FALSE: main, the Hangar does not check the frozen mark

VARIABLES
    owner,      \* registry: partition -> ownership row [node, gen]; gen 0 = id not in use
    retired,    \* registry: partitions a lineage operation retired
    lineage,    \* registry: the lineage records, in the order they were applied
    saves,      \* registry: the catalogued saves
    nparts,     \* registry: highest partition id in use
    world,      \* history: the members each partition should have (never read by an action)
    gone,       \* history: the grids destroyed (never read by an action)
    reqs,       \* registrations sent by nodes; never removed (late, repeated, lost)
    live,       \* node memory: node -> partition -> the copy it simulates [gen, mem, seq]
    up,         \* node process is running
    fenced,     \* node runs although the registry declared it dead (zombie)
    reach,      \* the host of the node, and with it its save files, exists
    clk,        \* node memory: its cluster clock
    topo,       \* node memory: cluster time of its last lineage operation
    cnt         \* budgets used

vars == <<owner, retired, lineage, saves, nparts, world, gone, reqs, live, up, fenced, reach, clk,
          topo, cnt>>

Parts == 1..MaxPart
Inf == 1000         \* later than every time and generation
NoCopy == [gen |-> 0, mem |-> {}, seq |-> 0]
NoSave == [p |-> 0, gen |-> 0, seq |-> 0, kind |-> "none", time |-> 0, mem |-> {}, node |-> None,
           holders |-> {}]
Max(a, b) == IF a > b THEN a ELSE b

NodeSymmetry == Permutations(Nodes)

-----------------------------------------------------------------------------
(* The catalog as the registry reads it. S is the set of save rows, so that *)
(* a property can compare the cover before and after retention.             *)

SavesOf(S, p) == {s \in S : s.p = p}
Older(a, b) == a.gen < b.gen \/ (a.gen = b.gen /\ a.seq < b.seq)     \* SaveId.CompareTo
NewestOf(c) == IF c = {} THEN NoSave ELSE CHOOSE s \in c : \A t \in c : t = s \/ Older(t, s)
Reachable(s) == \E h \in s.holders : reach[h]

Producing(p) == {i \in 1..Len(lineage) : \E o \in lineage[i].outs : o[1] = p}
OutGen(l, p) == (CHOOSE o \in l.outs : o[1] = p)[2]     \* SplitOutputGeneration
IsTransfer(l) == l.src # 0

(* Where a save and a lineage record stand in a partition's history. main   *)
(* reads the cluster time the node stamped; GenCuts reads the generations.  *)
SavePos(s) == IF GenCuts THEN s.gen ELSE s.time
LinPos(i, p) == IF GenCuts THEN OutGen(lineage[i], p) ELSE lineage[i].time
\* The bound under which an input of record i is read: "before the operation".
InputBound(i, in) == IF GenCuts THEN in[2] + 1 ELSE lineage[i].time

\* GatewayRegistry.Newest: the newest reachable save of p before `until`.
Newest(S, p, until) == NewestOf({s \in SavesOf(S, p) : SavePos(s) < until /\ Reachable(s)})

(* GatewayRegistry.ResolveCover / EnterCoverHop. The result is a set of     *)
(* <<save, filter>>: load the save, keep the entities in the filter.        *)
RECURSIVE Cover(_, _, _, _)
Cover(S, p, until, filter) ==
    IF filter = {} THEN {}
    ELSE
        LET newest == Newest(S, p, until)
            splits == {i \in Producing(p) : lineage[i].kind = "S" /\ LinPos(i, p) < until}
            \* OrderByDescending(ClusterTime).FirstOrDefault(): the latest; on a tie the first one
            split == IF splits = {} THEN 0
                     ELSE CHOOSE i \in splits : \A j \in splits :
                            \/ j = i \/ LinPos(j, p) < LinPos(i, p)
                            \/ (LinPos(j, p) = LinPos(i, p) /\ i < j)
            \* T-0339: a save from before a split that kept the id is the parent's state
            anchor == IF newest # NoSave /\ split # 0 /\ newest.gen < OutGen(lineage[split], p)
                      THEN NoSave ELSE newest
            after == IF anchor # NoSave THEN SavePos(anchor)
                     ELSE IF split # 0 THEN LinPos(split, p) ELSE 0
            parents == IF IsTransfer(lineage[split]) /\ lineage[split].src = p
                       THEN {in \in lineage[split].ins : in[1] = p}
                       ELSE lineage[split].ins
            viaSplit == IF anchor = NoSave /\ split # 0
                        THEN UNION {Cover(S, in[1], InputBound(split, in),
                                          lineage[split].mem[p] \cap filter) : in \in parents}
                        ELSE {}
            merges == {i \in Producing(p) : /\ lineage[i].kind = "M"
                                            /\ LinPos(i, p) > after
                                            /\ LinPos(i, p) < until}
            viaMerges == UNION {UNION {Cover(S, in[1], InputBound(m, in), filter)
                                       : in \in {x \in lineage[m].ins : x[1] # p}} : m \in merges}
        IN (IF anchor = NoSave THEN {} ELSE {<<anchor, filter>>}) \cup viaSplit \cup viaMerges

CoverOf(S, p) == Cover(S, p, Inf, Ents)
\* PartitionPersistence.LoadRecovery: every file cut to its filter, an entity is taken once.
CoverEnts(S, p) == UNION {c[1].mem \cap c[2] : c \in CoverOf(S, p)}

(* GatewayRegistry.PlanRetention: the KeepN newest of a partition (one of a *)
(* retired one) and every save a cover reaches.                             *)
Retained ==
    {s \in saves : Cardinality({t \in SavesOf(saves, s.p) : Older(s, t)})
                    < (IF s.p \in retired THEN 1 ELSE KeepN)}
    \cup UNION {{c[1] : c \in CoverOf(saves, p)} : p \in 1..nparts}

-----------------------------------------------------------------------------
Init ==
    \E n \in Nodes :
        LET members == [p \in Parts |-> IF p = 1 THEN InitA ELSE IF p = 2 THEN InitB ELSE {}]
            used == {p \in Parts : members[p] # {}}
        IN  /\ owner = [p \in Parts |-> IF p \in used THEN [node |-> n, gen |-> 1]
                                        ELSE [node |-> None, gen |-> 0]]
            /\ retired = {}
            /\ lineage = <<>>
            \* the world as converted: one save of each partition
            /\ saves = {[p |-> p, gen |-> 1, seq |-> 1, kind |-> "Conversion", time |-> 0,
                         mem |-> members[p], node |-> n, holders |-> {n}] : p \in used}
            /\ nparts = Cardinality(used)
            /\ world = members
            /\ gone = {}
            /\ reqs = {}
            /\ live = [m \in Nodes |-> [p \in Parts |->
                        IF m = n /\ p \in used THEN [gen |-> 1, mem |-> members[p], seq |-> 1]
                        ELSE NoCopy]]
            /\ up = [m \in Nodes |-> TRUE]
            /\ fenced = [m \in Nodes |-> FALSE]
            /\ reach = [m \in Nodes |-> TRUE]
            /\ clk = [m \in Nodes |-> 1]
            /\ topo = [m \in Nodes |-> 0]
            /\ cnt = [saves |-> 0, splits |-> 0, merges |-> 0, transfers |-> 0, handovers |-> 0,
                      crashes |-> 0, falseDeaths |-> 0, hostLosses |-> 0, gwLosses |-> 0,
                      destroys |-> 0, deaths |-> 0, drains |-> 0]

\* The node holds the partition and the registry agrees.
Owns(n, p) == /\ up[n] /\ ~fenced[n]
              /\ live[n][p] # NoCopy
              /\ owner[p].node = n /\ owner[p].gen = live[n][p].gen

(* ClusterClock: a node's estimate of the Gateway clock. It never runs      *)
(* backwards, and two nodes can disagree (it is slewed up to 2 s of error). *)
Stamped(n, t) ==    \* the clock after a record was stamped t
    IF ClockTies \/ GenCuts THEN clk
    ELSE [m \in Nodes |-> IF m = n \/ ~ClockSkew THEN Max(clk[m], t + 1) ELSE clk[m]]

Tick(n) ==
    /\ (ClockSkew \/ ClockTies) /\ ~GenCuts      \* GenCuts reads no time: the clocks stand still
    /\ clk[n] < MaxTime
    /\ clk' = [m \in Nodes |-> IF m = n \/ ~ClockSkew THEN clk[m] + 1 ELSE clk[m]]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, world, gone, reqs,
                   live, up, fenced, reach, topo, cnt>>

(* PartitionPersistence.QueueCaptured / QueueHandoverTeeAsync and WriteLoop: *)
(* write the save file and send its registration. A zombie does it too: its *)
(* late flush. The save takes the next sequence and keeps it whatever the   *)
(* registry answers (SaveSequencePolicy.AfterSave, SE-2345): a number is    *)
(* given back only when no file was written, which is no step here.         *)
Capture(n, p, kind) ==
    /\ up[n] /\ live[n][p] # NoCopy
    /\ live[n][p].mem # {}      \* a memberless partition gets no capture (SE-2039)
    /\ kind = "HandoverTee" => Owns(n, p) /\ cnt.handovers < MaxHandovers
    /\ cnt.saves < MaxSaves
    /\ clk[n] <= MaxTime
    /\ LET copy == live[n][p] IN
        /\ reqs' = reqs \cup {[p |-> p, gen |-> copy.gen, seq |-> copy.seq + 1, kind |-> kind,
                               time |-> IF GenCuts THEN 0 ELSE clk[n], mem |-> copy.mem,
                               node |-> n]}
        /\ live' = [live EXCEPT ![n][p].seq = copy.seq + 1]
    /\ clk' = Stamped(n, clk[n])
    /\ cnt' = [cnt EXCEPT !.saves = @ + 1]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, world, gone, up, fenced, reach, topo>>

\* SaveId: partition, generation and sequence name one save.
SameId(x, y) == x.p = y.p /\ x.gen = y.gen /\ x.seq = y.seq
\* What RegisterSave compares of a catalogued row (kind, size, checksum, cluster time).
SameContent(x, y) == x.kind = y.kind /\ x.mem = y.mem /\ x.time = y.time

(* GatewayRegistry.RegisterSave. The fence: the sender owns the partition   *)
(* at exactly the save's generation. A SaveId that is catalogued: with the  *)
(* same content the row is the answer and nothing changes (no step here),   *)
(* with other content it is refused (SaveContentConflictException, SE-2345).*)
(* A new SaveId must be later than every catalogued one of its generation.  *)
RegisterSave(r) ==
    /\ owner[r.p].node = r.node /\ owner[r.p].gen = r.gen
    /\ ~\E s \in saves : SameId(s, r)
    /\ \A s \in SavesOf(saves, r.p) : s.gen = r.gen => s.seq < r.seq
    /\ saves' = saves \cup {[p |-> r.p, gen |-> r.gen, seq |-> r.seq, kind |-> r.kind,
                             time |-> r.time, mem |-> r.mem, node |-> r.node, holders |-> {r.node}]}
    /\ UNCHANGED <<owner, retired, lineage, nparts, world, gone, reqs, live,
                   up, fenced, reach, clk, topo, cnt>>

\* GatewayRegistry.RegisterHolder after a replica push: a second location of the newest save.
Replicate(s, n) ==
    /\ Replication
    /\ s = NewestOf(SavesOf(saves, s.p))
    /\ Reachable(s) /\ reach[n] /\ n \notin s.holders
    /\ saves' = (saves \ {s}) \cup {[s EXCEPT !.holders = @ \cup {n}]}
    /\ UNCHANGED <<owner, retired, lineage, nparts, world, gone, reqs, live,
                   up, fenced, reach, clk, topo, cnt>>

\* PartitionMembership.NextChangeTime: the clock, but strictly after the node's previous change.
ChangeTime(n) == IF GenCuts THEN 0 ELSE Max(clk[n], topo[n] + 1)

(* GatewayRegistry.ApplyLineage, Split with one input. keep: the first      *)
(* output keeps the input's id one generation on (T-0339). Else the input   *)
(* is retired and both outputs get new ids at generation 1.                 *)
Split(n, p, keep, part) ==
    LET t == ChangeTime(n)
        g == owner[p].gen
        rest == live[n][p].mem \ part
        o1 == IF keep THEN p ELSE nparts + 1
        o2 == IF keep THEN nparts + 1 ELSE nparts + 2
        g1 == IF keep THEN g + 1 ELSE 1
    IN  /\ Owns(n, p)
        /\ cnt.splits < MaxSplits
        /\ part # {} /\ rest # {}
        /\ o2 <= MaxPart /\ t <= MaxTime
        /\ lineage' = Append(lineage, [kind |-> "S", src |-> 0, ins |-> {<<p, g>>},
                                       outs |-> {<<o1, g1>>, <<o2, 1>>},
                                       mem |-> (o1 :> part) @@ (o2 :> rest), time |-> t])
        /\ owner' = [q \in Parts |->
                        IF q = o1 THEN [node |-> n, gen |-> g1]
                        ELSE IF q = o2 THEN [node |-> n, gen |-> 1]
                        ELSE IF q = p THEN [node |-> None, gen |-> g + 1]
                        ELSE owner[q]]
        /\ retired' = IF keep THEN retired ELSE retired \cup {p}
        /\ nparts' = o2
        /\ world' = [q \in Parts |-> IF q = o1 THEN part ELSE IF q = o2 THEN rest
                                     ELSE IF q = p THEN {} ELSE world[q]]
        /\ live' = [live EXCEPT ![n] = [q \in Parts |->
                        IF q = o1 THEN [gen |-> g1, mem |-> part, seq |-> 0]
                        ELSE IF q = o2 THEN [gen |-> 1, mem |-> rest, seq |-> 0]
                        ELSE IF q = p THEN NoCopy
                        ELSE live[n][q]]]
        /\ topo' = [topo EXCEPT ![n] = t]
        /\ clk' = Stamped(n, t)
        /\ cnt' = [cnt EXCEPT !.splits = @ + 1]
        /\ UNCHANGED <<saves, gone, reqs, up, fenced, reach>>

\* ApplyLineage, Merge: q is absorbed and retired, p survives one generation on.
Merge(n, q, p) ==
    LET t == ChangeTime(n)
        gp == owner[p].gen
        gq == owner[q].gen
        all == live[n][p].mem \cup live[n][q].mem
    IN  /\ p # q /\ Owns(n, p) /\ Owns(n, q)
        /\ live[n][p].mem # {} /\ live[n][q].mem # {}
        /\ cnt.merges < MaxMerges
        /\ t <= MaxTime
        /\ lineage' = Append(lineage, [kind |-> "M", src |-> 0, ins |-> {<<p, gp>>, <<q, gq>>},
                                       outs |-> {<<p, gp + 1>>}, mem |-> (p :> all), time |-> t])
        /\ owner' = [owner EXCEPT ![p] = [node |-> n, gen |-> gp + 1],
                                  ![q] = [node |-> None, gen |-> gq + 1]]
        /\ retired' = retired \cup {q}
        /\ world' = [world EXCEPT ![p] = all, ![q] = {}]
        /\ live' = [live EXCEPT ![n][p] = [gen |-> gp + 1, mem |-> all, seq |-> 0],
                                ![n][q] = NoCopy]
        /\ topo' = [topo EXCEPT ![n] = t]
        /\ clk' = Stamped(n, t)
        /\ cnt' = [cnt EXCEPT !.merges = @ + 1]
        /\ UNCHANGED <<saves, nparts, gone, reqs, up, fenced, reach>>

(* ApplyLineage, a transfer (T-0339 design C): a split with two inputs      *)
(* whose outputs are the same two ids, each one generation on. `moved`      *)
(* leaves s for d.                                                          *)
Transfer(n, s, d, moved) ==
    LET t == ChangeTime(n)
        gs == owner[s].gen
        gd == owner[d].gen
        left == live[n][s].mem \ moved
        joined == live[n][d].mem \cup moved
    IN  /\ s # d /\ Owns(n, s) /\ Owns(n, d)
        /\ live[n][d].mem # {}
        /\ cnt.transfers < MaxTransfers
        /\ moved # {} /\ moved \subseteq live[n][s].mem /\ left # {}
        /\ t <= MaxTime
        /\ lineage' = Append(lineage, [kind |-> "S", src |-> s, ins |-> {<<s, gs>>, <<d, gd>>},
                                       outs |-> {<<s, gs + 1>>, <<d, gd + 1>>},
                                       mem |-> (s :> left) @@ (d :> joined), time |-> t])
        /\ owner' = [owner EXCEPT ![s].gen = gs + 1, ![d].gen = gd + 1]
        /\ world' = [world EXCEPT ![s] = left, ![d] = joined]
        /\ live' = [live EXCEPT ![n][s] = [gen |-> gs + 1, mem |-> left, seq |-> 0],
                                ![n][d] = [gen |-> gd + 1, mem |-> joined, seq |-> 0]]
        /\ topo' = [topo EXCEPT ![n] = t]
        /\ clk' = Stamped(n, t)
        /\ cnt' = [cnt EXCEPT !.transfers = @ + 1]
        /\ UNCHANGED <<retired, saves, nparts, gone, reqs, up, fenced, reach>>

(* GatewayRegistry.Commit of a handover, reduced to what the catalog sees:  *)
(* the tee of this generation is catalogued (the Gateway waits for it:      *)
(* tee-status, or TeeCatalogued when the source died), then the row moves   *)
(* to the target one generation on. The target runs the tee's content.      *)
HandoverCommit(src, dst, tee) ==
    LET p == tee.p IN
    /\ tee \in saves /\ tee.kind = "HandoverTee"
    /\ src # dst
    /\ owner[p].node = src /\ owner[p].gen = tee.gen
    \* the source froze the partition at the tee: nothing was captured after it
    /\ up[src] => (live[src][p].gen = tee.gen /\ live[src][p].seq = tee.seq
                   /\ live[src][p].mem # {})
    /\ up[dst] /\ ~fenced[dst]
    /\ cnt.handovers < MaxHandovers
    /\ owner' = [owner EXCEPT ![p] = [node |-> dst, gen |-> tee.gen + 1]]
    /\ live' = [live EXCEPT ![src][p] = NoCopy,
                            ![dst][p] = [gen |-> tee.gen + 1, mem |-> tee.mem, seq |-> 0]]
    /\ cnt' = [cnt EXCEPT !.handovers = @ + 1]
    /\ UNCHANGED <<retired, lineage, saves, nparts, world, gone, reqs, up, fenced, reach, clk, topo>>

(* GatewayRegistry.ClaimRecoveries and PartitionPersistence.LoadRecovery in *)
(* one step: an unowned, not retired partition with a cover goes to a       *)
(* serving node, which loads the cover. The node saves and hands over       *)
(* nothing of it before the load is complete (RecoveryLoading, SE-2311),    *)
(* which is what lets claim and load be one step.                           *)
Recover(n, p) ==
    /\ up[n] /\ ~fenced[n]
    /\ owner[p].gen > 0 /\ owner[p].node = None /\ p \notin retired
    /\ CoverOf(saves, p) # {}
    /\ owner' = [owner EXCEPT ![p].node = n]
    /\ live' = [live EXCEPT ![n][p] =
                    [gen |-> owner[p].gen, mem |-> CoverEnts(saves, p), seq |-> 0]]
    /\ world' = [world EXCEPT ![p] = CoverEnts(saves, p)]
    /\ UNCHANGED <<retired, lineage, saves, nparts, gone, reqs, up, fenced, reach, clk, topo, cnt>>

\* PlanRetention and AcknowledgeDelete in one step: every row that is not retained goes.
Retention ==
    /\ \E n \in Nodes : up[n] /\ reach[n]       \* "never plan retention while no holder is usable"
    /\ Retained # saves
    /\ saves' = Retained
    /\ UNCHANGED <<owner, retired, lineage, nparts, world, gone, reqs, live,
                   up, fenced, reach, clk, topo, cnt>>

(* SE-2039 and SE-2458: a member leaves the census without the cluster     *)
(* closing it. PartitionManager drops a layout whose members all left and   *)
(* classifies it: destroyed, unless a member is still alive outside the     *)
(* census (main) or still alive AND saved (DeadBodyCounts). A destroyed one  *)
(* gets its empty Final (PartitionPersistence.ReleaseDestroyed and           *)
(* ReleaseEmptied); else the row stays here with its newest save as it was.  *)
Leave(n, p, e, counts) ==
    LET copy == live[n][p]
        rest == copy.mem \ {e}
    IN  /\ IF rest = {} /\ counts
           THEN /\ clk[n] <= MaxTime
                /\ reqs' = reqs \cup {[p |-> p, gen |-> copy.gen, seq |-> copy.seq + 1,
                                       kind |-> "Final", time |-> IF GenCuts THEN 0 ELSE clk[n],
                                       mem |-> {}, node |-> n]}
                /\ live' = [live EXCEPT ![n][p] = [gen |-> copy.gen, mem |-> {}, seq |-> copy.seq + 1]]
                /\ clk' = Stamped(n, clk[n])
           ELSE /\ live' = [live EXCEPT ![n][p].mem = rest]
                /\ UNCHANGED <<reqs, clk>>
        /\ world' = [world EXCEPT ![p] = @ \ {e}]

(* A handover froze the partition at its tee and has not released the copy *)
(* yet: the tee is the copy's last capture.                                 *)
Frozen(n, p) == \E r \in reqs : /\ r.node = n /\ r.p = p /\ r.kind = "HandoverTee"
                                /\ r.gen = live[n][p].gen /\ r.seq = live[n][p].seq

\* The Hangar stores a grid, a grinder takes its last block, a plugin or an admin deletes it.
Destroy(n, p, e) ==
    /\ Owns(n, p) /\ e \in live[n][p].mem \ Bodies
    /\ FrozenStoreRefused => ~Frozen(n, p)
    /\ cnt.destroys < MaxDestroys
    /\ Leave(n, p, e, TRUE)
    /\ gone' = gone \cup {e}
    /\ cnt' = [cnt EXCEPT !.destroys = @ + 1]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, up, fenced, reach, topo>>

(* A body dies: MyCharacter.Die sets Save false, so it leaves the census,   *)
(* but the corpse stays an entity. A recovered stale body is screened by    *)
(* T-0237, so bodies are not in `gone`.                                     *)
Die(n, p, b) ==
    /\ Owns(n, p) /\ b \in live[n][p].mem \cap Bodies
    /\ ~Frozen(n, p)            \* a frozen body takes no damage
    /\ cnt.deaths < MaxDeaths
    /\ Leave(n, p, b, DeadBodyCounts)
    /\ cnt' = [cnt EXCEPT !.deaths = @ + 1]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, gone, up, fenced, reach, topo>>

(* PartitionPersistence.UpdateDrain: a closed node releases a memberless    *)
(* row unowned once no save of it is pending; its newest save stands. The   *)
(* earlier release of an empty Final (ReleaseEmptyRecoveries) ends the same.*)
DrainRelease(n, p) ==
    LET copy == live[n][p] IN
    /\ Owns(n, p) /\ copy.mem = {}
    /\ cnt.drains < MaxDrains
    /\ copy.seq = 0 \/ \E s \in saves : s.p = p /\ s.gen = copy.gen /\ s.seq = copy.seq
    /\ owner' = [owner EXCEPT ![p] = [node |-> None, gen |-> owner[p].gen + 1]]
    /\ live' = [live EXCEPT ![n][p] = NoCopy]
    /\ cnt' = [cnt EXCEPT !.drains = @ + 1]
    /\ UNCHANGED <<retired, lineage, saves, nparts, world, gone, reqs, up, fenced, reach, clk, topo>>

-----------------------------------------------------------------------------
(* Failures *)

NodeCrash(n) ==
    /\ up[n]
    /\ cnt.crashes < MaxNodeCrashes
    /\ up' = [up EXCEPT ![n] = FALSE]
    /\ fenced' = [fenced EXCEPT ![n] = FALSE]
    /\ live' = [live EXCEPT ![n] = [p \in Parts |-> NoCopy]]
    /\ topo' = [topo EXCEPT ![n] = 0]
    /\ cnt' = [cnt EXCEPT !.crashes = @ + 1]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, world, gone, reqs, reach, clk>>

\* The host is gone for good, with the node and every save file on it.
HostLoss(n) ==
    /\ reach[n]
    /\ cnt.hostLosses < MaxHostLosses
    /\ reach' = [reach EXCEPT ![n] = FALSE]
    /\ up' = [up EXCEPT ![n] = FALSE]
    /\ fenced' = [fenced EXCEPT ![n] = FALSE]
    /\ live' = [live EXCEPT ![n] = [p \in Parts |-> NoCopy]]
    /\ topo' = [topo EXCEPT ![n] = 0]
    /\ cnt' = [cnt EXCEPT !.hostLosses = @ + 1]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, world, gone, reqs, clk>>

(* GatewayRegistry.ExpireLeases / ReleaseOwnership: the node's lease lapsed, *)
(* every row it owned is released one generation on. A node that still runs *)
(* is a zombie from here until it notices.                                  *)
NodeDeclaredDead(n) ==
    /\ \E p \in Parts : owner[p].node = n
    /\ \/ ~up[n] /\ UNCHANGED <<fenced, cnt>>
       \/ /\ up[n] /\ cnt.falseDeaths < MaxFalseDeaths
          /\ fenced' = [fenced EXCEPT ![n] = TRUE]
          /\ cnt' = [cnt EXCEPT !.falseDeaths = @ + 1]
    /\ owner' = [p \in Parts |-> IF owner[p].node = n THEN [node |-> None, gen |-> owner[p].gen + 1]
                                 ELSE owner[p]]
    /\ UNCHANGED <<retired, lineage, saves, nparts, world, gone, reqs, live, up, reach, clk, topo>>

\* The zombie learns it is fenced: it drops what it held and comes back as a new incarnation.
FencedExit(n) ==
    /\ up[n] /\ fenced[n]
    /\ fenced' = [fenced EXCEPT ![n] = FALSE]
    /\ live' = [live EXCEPT ![n] = [p \in Parts |-> NoCopy]]
    /\ topo' = [topo EXCEPT ![n] = 0]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, world, gone, reqs, up, reach, clk, cnt>>

\* A crashed node starts again once the registry has released what its old incarnation held.
NodeRestart(n) ==
    /\ ~up[n] /\ reach[n]
    /\ \A p \in Parts : owner[p].node # n
    /\ up' = [up EXCEPT ![n] = TRUE]
    /\ UNCHANGED <<owner, retired, lineage, saves, nparts, world, gone, reqs,
                   live, fenced, reach, clk, topo, cnt>>

(* An unclean Gateway stop loses up to a flush interval of registry writes  *)
(* (StateDurability.md). Reduced to the catalog: the newest save row of a   *)
(* partition is forgotten; the file stays on the node's disk.               *)
GatewayLosesSave(s) ==
    /\ cnt.gwLosses < MaxGwLosses
    /\ s = NewestOf(SavesOf(saves, s.p)) /\ s.kind # "Conversion"
    /\ saves' = saves \ {s}
    /\ cnt' = [cnt EXCEPT !.gwLosses = @ + 1]
    /\ UNCHANGED <<owner, retired, lineage, nparts, world, gone, reqs,
                   live, up, fenced, reach, clk, topo>>

-----------------------------------------------------------------------------
(* The steps whose choice depends on the state get a name of their own:    *)
(* TLC names a step of a counterexample after the definition it is in.     *)
Register == \E r \in reqs : RegisterSave(r)
ReplicaPush == \E s \in saves, n \in Nodes : Replicate(s, n)
GatewayRestart == \E s \in saves : GatewayLosesSave(s)
SplitAny == \E n \in Nodes, p \in Parts, keep \in BOOLEAN :
                \E part \in SUBSET live[n][p].mem : Split(n, p, keep, part)
TransferAny == \E n \in Nodes, p, q \in Parts :
                \E moved \in SUBSET live[n][p].mem : Transfer(n, p, q, moved)
Handover == \E n, m \in Nodes, s \in saves : HandoverCommit(n, m, s)

Next ==
    \/ \E n \in Nodes : Tick(n) \/ NodeCrash(n) \/ HostLoss(n) \/ NodeDeclaredDead(n)
                        \/ FencedExit(n) \/ NodeRestart(n)
    \/ \E n \in Nodes, p \in Parts : Capture(n, p, "Periodic") \/ Capture(n, p, "HandoverTee")
                                     \/ Recover(n, p) \/ DrainRelease(n, p)
    \/ \E n \in Nodes, p \in Parts, e \in Ents : Destroy(n, p, e) \/ Die(n, p, e)
    \/ \E n \in Nodes, p, q \in Parts : Merge(n, q, p)
    \/ Register \/ ReplicaPush \/ GatewayRestart \/ SplitAny \/ TransferAny \/ Handover
    \/ Retention

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ owner \in [Parts -> [node : Nodes \cup {None}, gen : Nat]]
    /\ retired \subseteq Parts
    /\ nparts \in 0..MaxPart
    /\ world \in [Parts -> SUBSET Ents]
    /\ gone \subseteq Ents \ Bodies
    /\ \A s \in saves : s.p \in Parts /\ s.gen >= 1 /\ s.seq >= 1 /\ s.mem \subseteq Ents
                        /\ s.holders \subseteq Nodes /\ s.holders # {}
    /\ \A n \in Nodes, p \in Parts : live[n][p].mem \subseteq Ents
    /\ up \in [Nodes -> BOOLEAN] /\ fenced \in [Nodes -> BOOLEAN] /\ reach \in [Nodes -> BOOLEAN]
    /\ clk \in [Nodes -> 0..(MaxTime + 1)]

Alive(p) == owner[p].gen > 0 /\ p \notin retired

(* S1. Write fencing (Persistence 8.2 invariant 1, the catalog's half): a   *)
(* catalogued save was written by the owner of its generation, so a zombie's*)
(* flush or a late registration never becomes a row.                        *)
FencedWrites ==
    \A s \in saves :
        /\ s.gen <= owner[s.p].gen
        /\ s.gen = owner[s.p].gen => owner[s.p].node = s.node

\* S2. A retired partition never comes back: nobody owns it and no save is added to it.
RetiredStaysRetired == \A p \in retired : owner[p].node = None

(* S3. No entity twice (invariant 2): no entity is a member of two          *)
(* partitions that nodes own, so recovery never restores what lives         *)
(* elsewhere. Copies of a zombie are not counted: Models 2 owns those.      *)
NoEntityTwice ==
    \A e \in Ents :
        Cardinality({p \in Parts : \E n \in Nodes : Owns(n, p) /\ e \in live[n][p].mem}) <= 1

(* S4. Nothing saved is left out (invariants 3 and 4): an entity a          *)
(* partition should have, and that a reachable catalogued save holds, is in *)
(* the partition's cover. What recovery loses is what was never saved or    *)
(* whose every copy is gone.                                                *)
NoSavedLoss ==
    \A p \in Parts : Alive(p) =>
        \A e \in world[p] :
            (\E s \in saves : Reachable(s) /\ e \in s.mem) => e \in CoverEnts(saves, p)

(* The state of a partition id between two splits that produced it is one   *)
(* lineage node; saves of different nodes of an id are different things.    *)
LineageNode(s) ==
    Cardinality({i \in Producing(s.p) : lineage[i].kind = "S" /\ OutGen(lineage[i], s.p) <= s.gen})

(* S5. Newest save of a lineage node (invariant 4): the cover never takes a *)
(* save when a newer reachable one of the same lineage node is catalogued.  *)
NewestSelected ==
    \A p \in Parts : Alive(p) =>
        \A c \in CoverOf(saves, p) :
            ~\E s \in SavesOf(saves, c[1].p) :
                Reachable(s) /\ LineageNode(s) = LineageNode(c[1]) /\ Older(c[1], s)

\* S6. One save per lineage node (invariant 4): a cover never mixes two saves of one.
OneSavePerLineageNode ==
    \A p \in Parts : Alive(p) =>
        \A c, d \in CoverOf(saves, p) :
            (c[1].p = d[1].p /\ LineageNode(c[1]) = LineageNode(d[1])) => c[1] = d[1]

(* S7. Retention (5.6): it never deletes the newest save of a partition, and *)
(* what a recovery of any partition would restore is the same after it.     *)
RetentionKeepsCovers ==
    [][(saves' # saves /\ saves' \subseteq saves /\ cnt' = cnt) =>
            /\ \A p \in Parts : SavesOf(saves, p) # {} => NewestOf(SavesOf(saves, p)) \in saves'
            /\ \A p \in Parts : Alive(p) => CoverEnts(saves', p) = CoverEnts(saves, p)]_vars

(* S9. A SaveId names one content for good (SE-2345): no two save files,     *)
(* catalogued or still on their way, share an id with different content.    *)
SaveIdNamesOneContent ==
    /\ \A x, y \in reqs : SameId(x, y) => x = y
    /\ \A s \in saves : \A r \in reqs : SameId(s, r) => SameContent(s, r) /\ s.node = r.node

(* S10. No resurrection (SE-2039, SE-2458): a destroyed grid never comes   *)
(* back. With the Hangar it is in storage and in the world at once. Only    *)
(* without failures: a crash rolls back to the newest save, so a grid      *)
(* destroyed since then comes back by design (the rollback window).         *)
NoResurrection ==
    \A e \in gone : \A n \in Nodes, p \in Parts : e \notin live[n][p].mem

\* S8. Monotonic history (invariant 4): a partition's generation never goes back.
GenerationsGrow == [][\A p \in Parts : owner'[p].gen >= owner[p].gen]_vars

=============================================================================
