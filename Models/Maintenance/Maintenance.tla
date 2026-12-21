---------------------------- MODULE Maintenance ----------------------------
EXTENDS Naturals
\* Idle: regular slots that simulate nothing at the request (no partition, unit or body). Loading: those of them still
\* loading the world. Settled: a slot acknowledges only with no Registry write of its own on the way (SE-2943).
\* SweepHolds: the lease sweep gives a lost owner's unit to no slot while the marker is set (SE-2943).
CONSTANTS Nodes, Gateway, Idle, Loading, Settled, SweepHolds
VARIABLES phase, held, ack, marker, serving, up, changed, frozen, blocked, drained,
          standby, asked, lost, blind, content, loaded, inflight, late, moved
v == <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, standby, asked, lost, blind,
       content, loaded, inflight, late, moved>>
\* The standby World Authority (WA swaps only): alive, asked since the freeze, died before it asked.
sv == <<standby, asked, lost, blind>>
\* The slots the barrier counts (the WA and every slot with a partition row), and the slots past their world load.
lv == <<content, loaded>>
\* SE-2943: the slots with a unit save, regroup or load on its way to the Registry, and whether one landed after its
\* slot acknowledged the pause; whether the sweep moved a unit while the marker was set.
wv == <<inflight, late, moved>>

Init == /\ phase = "prepare" /\ held = {} /\ ack = {} /\ marker = TRUE
        /\ serving = TRUE /\ up = TRUE /\ changed = FALSE
        /\ frozen = FALSE /\ blocked = {} /\ drained = FALSE
        /\ standby = ~Gateway /\ asked = FALSE /\ lost = FALSE /\ blind = FALSE
        /\ content = Nodes \ Idle /\ loaded = Nodes \ Loading
        /\ inflight = {} /\ late = FALSE /\ moved = FALSE

\* A game thread blocked on a frozen command acknowledges from its wait (MaintenancePause.WhileWaiting).
\* Only a ready frame acknowledges, so a slot still loading the world cannot (BeforeFrame(ready)).
Pause(n) == /\ up = TRUE /\ marker = TRUE /\ n \notin ack /\ n \in loaded
            /\ (Settled => n \notin inflight)
            /\ held' = held \cup {n} /\ ack' = ack \cup {n}
            /\ UNCHANGED <<phase, marker, serving, up, changed, frozen, blocked, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
\* The command freeze renews the pause ID, so every slot must acknowledge again.
\* SE-2830: the barrier (AllPaused) waits for the counted slots only, not for an idle one still loading.
Freeze == /\ up = TRUE /\ phase = "prepare" /\ ~frozen /\ content \subseteq ack
          /\ frozen' = TRUE /\ ack' = {} /\ asked' = FALSE
          /\ UNCHANGED <<phase, held, marker, serving, up, changed, blocked, drained, standby, lost, blind>>
          /\ UNCHANGED lv /\ UNCHANGED wv
\* A plugin on a held game thread sends a global command, which waits out the freeze.
Block(n) == /\ frozen /\ n \in held /\ n \notin blocked
            /\ blocked' = blocked \cup {n}
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
\* No pulse from a held game thread for the stall window: the Registry drains the node.
Stall(n) == /\ marker = TRUE /\ n \in held /\ n \notin ack /\ ~ENABLED Pause(n) /\ up = TRUE
            /\ drained' = TRUE
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
\* The old WA is closed only once the standby has asked since the freeze.
Cut == /\ up = TRUE /\ phase = "prepare" /\ frozen /\ content \subseteq ack
       /\ (Gateway \/ asked)
       /\ phase' = "recover" /\ changed' = TRUE
       /\ up' = ~Gateway /\ serving' = Gateway /\ ack' = {}
       /\ blind' = (~Gateway /\ lost)
       /\ UNCHANGED <<marker, held, frozen, blocked, drained, standby, asked, lost>> /\ UNCHANGED lv /\ UNCHANGED wv
\* The parked standby asks the Gateway every second while it lives.
Poll == /\ ~Gateway /\ standby /\ frozen /\ phase = "prepare" /\ ~asked /\ asked' = TRUE
        /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, standby, lost, blind>>
        /\ UNCHANGED lv /\ UNCHANGED wv
\* The standby process dies before the cut. Dying after it asked is the window no check closes.
StandbyDies == /\ ~Gateway /\ standby /\ phase = "prepare" /\ standby' = FALSE /\ lost' = ~asked
               /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, asked, blind>>
               /\ UNCHANGED lv /\ UNCHANGED wv
Crash == /\ up = TRUE /\ marker = TRUE /\ up' = FALSE /\ ack' = {}
         /\ phase' = "recover" /\ UNCHANGED <<held, serving, marker, changed, frozen, blocked, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
Boot == /\ up = FALSE /\ up' = TRUE
        /\ UNCHANGED <<phase, held, ack, marker, serving, changed, frozen, blocked, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
Promote == /\ up = TRUE /\ serving = FALSE /\ serving' = TRUE
           /\ UNCHANGED <<phase, held, ack, marker, up, changed, frozen, blocked, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
\* The thaw answers every waiting command.
Finish == /\ up = TRUE /\ serving = TRUE /\ marker = TRUE
          /\ (phase = "prepare" \/ (phase = "recover" /\ content \subseteq ack))
          /\ marker' = FALSE /\ phase' = "done" /\ ack' = {}
          /\ frozen' = FALSE /\ blocked' = {}
          /\ UNCHANGED <<held, serving, up, changed, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
\* A slot finishes its world load. Its first ready frame holds when it has the request.
Load(n) == /\ n \notin loaded /\ loaded' = loaded \cup {n}
           /\ held' = IF marker THEN held \cup {n} ELSE held
           /\ UNCHANGED <<phase, ack, marker, serving, up, changed, frozen, blocked, drained, content>> /\ UNCHANGED sv /\ UNCHANGED wv
\* An idle slot that runs gains a partition row (ClaimRecoveries). During a pause it gets none until it has
\* acknowledged this phase, as the barrier does not wait for it.
Claim(n) == /\ up = TRUE /\ n \in Idle \ content /\ n \in loaded /\ (marker => n \in ack)
            /\ content' = content \cup {n}
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, loaded>>
            /\ UNCHANGED sv /\ UNCHANGED wv
\* A startup claim (ClaimPartition) before the first ready frame: it is not gated, and the slot is counted from now on.
Seed(n) == /\ up = TRUE /\ n \in Idle \ content /\ n \notin loaded /\ content' = content \cup {n}
           /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, loaded>>
           /\ UNCHANGED sv /\ UNCHANGED wv
\* SE-2943: a running slot sends a unit save, regroup, far riders report or load (GhostGrids.RegistryWrite). A held
\* game thread starts none.
Write(n) == /\ up = TRUE /\ n \in loaded /\ n \notin held /\ n \notin inflight
            /\ inflight' = inflight \cup {n} /\ UNCHANGED <<late, moved>>
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained>>
            /\ UNCHANGED sv /\ UNCHANGED lv
\* The write lands, or fails at a Gateway that is down. One landing after its slot acknowledged changes the
\* Registry behind the barrier.
Land(n) == /\ n \in inflight /\ inflight' = inflight \ {n} /\ late' = (late \/ (up /\ n \in ack))
           /\ UNCHANGED moved
           /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained>>
           /\ UNCHANGED sv /\ UNCHANGED lv
\* SE-2943: the lease sweep gives a lost owner's unit to slot n (ReconcileUnits, ReassignTarget); the owner itself is
\* left out, as the barrier no longer counts a lost slot. A slot the pause does not wait for takes none until it has
\* acknowledged, as in Claim. With SweepHolds no slot takes one while the marker is set.
Reassign(n) == /\ up = TRUE /\ n \in loaded /\ (marker => n \in ack) /\ ~(SweepHolds /\ marker)
               /\ content' = content \cup {n} /\ moved' = (moved \/ marker)
               /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, loaded>>
               /\ UNCHANGED sv /\ UNCHANGED <<inflight, late>>
Resume(n) == /\ marker = FALSE /\ n \in held /\ held' = held \ {n}
             /\ UNCHANGED <<phase, ack, marker, serving, up, changed, frozen, blocked, drained>> /\ UNCHANGED sv /\ UNCHANGED lv /\ UNCHANGED wv
Next == Freeze \/ Cut \/ Poll \/ StandbyDies \/ Crash \/ Boot \/ Promote \/ Finish
        \/ (\E n \in Nodes: Pause(n) \/ Block(n) \/ Stall(n) \/ Resume(n) \/ Load(n) \/ Claim(n) \/ Seed(n)
                            \/ Write(n) \/ Land(n) \/ Reassign(n))
\* A world load ends: a slot that never finishes is killed, which this model leaves out.
Spec == Init /\ [][Next]_v /\ SF_v(Boot) /\ SF_v(Promote) /\ SF_v(Finish)
        /\ (\A n \in Nodes: SF_v(Pause(n)) /\ WF_v(Resume(n)) /\ WF_v(Load(n)) /\ WF_v(Land(n)))
        /\ <>[]up
TypeOK == /\ phase \in {"prepare", "recover", "done"} /\ held \subseteq Nodes /\ ack \subseteq Nodes
          /\ blocked \subseteq Nodes
          /\ content \subseteq Nodes /\ loaded \subseteq Nodes /\ inflight \subseteq Nodes /\ late \in BOOLEAN
          /\ \A b \in {marker, serving, up, changed, frozen, drained, standby, asked, lost, blind}: b \in BOOLEAN
\* Every counted slot that runs frames has stopped before the replacement.
Barrier == changed /\ marker = TRUE => content \cap loaded \subseteq held
SafeRelease == ~marker => serving /\ up = TRUE
Fresh == ack \subseteq held
NoStallDrain == ~drained
\* The old WA is never closed for a standby that died before it asked since the freeze.
NoBlindCut == ~blind
\* SE-2943: no write of a slot lands after the slot acknowledged. Violated with Settled FALSE (LateWrite.cfg).
NoLateWrite == ~late
\* SE-2943: no unit row changes owner while the marker is set, so the swap hands over, and a backup takes, the rows
\* the held slots simulate. Violated with SweepHolds FALSE (ReassignDuringPause.cfg).
NoMoveBehindBarrier == ~moved
\* Expected to be violated (SpareCut.cfg): the replacement need not wait for a slot that was loading at the request.
SpareLoadsFirst == changed => Loading \subseteq loaded
EventuallyResumes == <>(~marker /\ held = {})
=============================================================================
