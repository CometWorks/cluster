---------------------------- MODULE Maintenance ----------------------------
EXTENDS Naturals
CONSTANTS Nodes, Gateway
VARIABLES phase, held, ack, marker, serving, up, changed, frozen, blocked, drained,
          standby, asked, lost, blind
v == <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, standby, asked, lost, blind>>
\* The standby World Authority (WA swaps only): alive, asked since the freeze, died before it asked.
sv == <<standby, asked, lost, blind>>

Init == /\ phase = "prepare" /\ held = {} /\ ack = {} /\ marker = TRUE
        /\ serving = TRUE /\ up = TRUE /\ changed = FALSE
        /\ frozen = FALSE /\ blocked = {} /\ drained = FALSE
        /\ standby = ~Gateway /\ asked = FALSE /\ lost = FALSE /\ blind = FALSE

\* A game thread blocked on a frozen command acknowledges from its wait (MaintenancePause.WhileWaiting).
Pause(n) == /\ up = TRUE /\ marker = TRUE /\ n \notin ack
            /\ held' = held \cup {n} /\ ack' = ack \cup {n}
            /\ UNCHANGED <<phase, marker, serving, up, changed, frozen, blocked, drained>> /\ UNCHANGED sv
\* The command freeze renews the pause ID, so every slot must acknowledge again.
Freeze == /\ up = TRUE /\ phase = "prepare" /\ ~frozen /\ ack = Nodes
          /\ frozen' = TRUE /\ ack' = {} /\ asked' = FALSE
          /\ UNCHANGED <<phase, held, marker, serving, up, changed, blocked, drained, standby, lost, blind>>
\* A plugin on a held game thread sends a global command, which waits out the freeze.
Block(n) == /\ frozen /\ n \in held /\ n \notin blocked
            /\ blocked' = blocked \cup {n}
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, drained>> /\ UNCHANGED sv
\* No pulse from a held game thread for the stall window: the Registry drains the node.
Stall(n) == /\ marker = TRUE /\ n \in held /\ n \notin ack /\ ~ENABLED Pause(n) /\ up = TRUE
            /\ drained' = TRUE
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked>> /\ UNCHANGED sv
\* The old WA is closed only once the standby has asked since the freeze.
Cut == /\ up = TRUE /\ phase = "prepare" /\ frozen /\ ack = Nodes
       /\ (Gateway \/ asked)
       /\ phase' = "recover" /\ changed' = TRUE
       /\ up' = ~Gateway /\ serving' = Gateway /\ ack' = {}
       /\ blind' = (~Gateway /\ lost)
       /\ UNCHANGED <<marker, held, frozen, blocked, drained, standby, asked, lost>>
\* The parked standby asks the Gateway every second while it lives.
Poll == /\ ~Gateway /\ standby /\ frozen /\ phase = "prepare" /\ ~asked /\ asked' = TRUE
        /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, standby, lost, blind>>
\* The standby process dies before the cut. Dying after it asked is the window no check closes.
StandbyDies == /\ ~Gateway /\ standby /\ phase = "prepare" /\ standby' = FALSE /\ lost' = ~asked
               /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained, asked, blind>>
Crash == /\ up = TRUE /\ marker = TRUE /\ up' = FALSE /\ ack' = {}
         /\ phase' = "recover" /\ UNCHANGED <<held, serving, marker, changed, frozen, blocked, drained>> /\ UNCHANGED sv
Boot == /\ up = FALSE /\ up' = TRUE
        /\ UNCHANGED <<phase, held, ack, marker, serving, changed, frozen, blocked, drained>> /\ UNCHANGED sv
Promote == /\ up = TRUE /\ serving = FALSE /\ serving' = TRUE
           /\ UNCHANGED <<phase, held, ack, marker, up, changed, frozen, blocked, drained>> /\ UNCHANGED sv
\* The thaw answers every waiting command.
Finish == /\ up = TRUE /\ serving = TRUE /\ marker = TRUE
          /\ (phase = "prepare" \/ (phase = "recover" /\ ack = Nodes))
          /\ marker' = FALSE /\ phase' = "done" /\ ack' = {}
          /\ frozen' = FALSE /\ blocked' = {}
          /\ UNCHANGED <<held, serving, up, changed, drained>> /\ UNCHANGED sv
Resume(n) == /\ marker = FALSE /\ n \in held /\ held' = held \ {n}
             /\ UNCHANGED <<phase, ack, marker, serving, up, changed, frozen, blocked, drained>> /\ UNCHANGED sv
Next == Freeze \/ Cut \/ Poll \/ StandbyDies \/ Crash \/ Boot \/ Promote \/ Finish
        \/ (\E n \in Nodes: Pause(n) \/ Block(n) \/ Stall(n) \/ Resume(n))
Spec == Init /\ [][Next]_v /\ SF_v(Boot) /\ SF_v(Promote) /\ SF_v(Finish)
        /\ (\A n \in Nodes: SF_v(Pause(n)) /\ WF_v(Resume(n)))
        /\ <>[]up
TypeOK == /\ phase \in {"prepare", "recover", "done"} /\ held \subseteq Nodes /\ ack \subseteq Nodes
          /\ blocked \subseteq Nodes
          /\ \A b \in {marker, serving, up, changed, frozen, drained, standby, asked, lost, blind}: b \in BOOLEAN
Barrier == changed /\ marker = TRUE => held = Nodes
SafeRelease == ~marker => serving /\ up = TRUE
Fresh == ack \subseteq held
NoStallDrain == ~drained
\* The old WA is never closed for a standby that died before it asked since the freeze.
NoBlindCut == ~blind
EventuallyResumes == <>(~marker /\ held = {})
=============================================================================
