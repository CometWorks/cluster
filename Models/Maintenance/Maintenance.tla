---------------------------- MODULE Maintenance ----------------------------
EXTENDS Naturals
CONSTANTS Nodes, Gateway, WaitAcks
VARIABLES phase, held, ack, marker, serving, up, changed, frozen, blocked, drained
v == <<phase, held, ack, marker, serving, up, changed, frozen, blocked, drained>>

Init == /\ phase = "prepare" /\ held = {} /\ ack = {} /\ marker = TRUE
        /\ serving = TRUE /\ up = TRUE /\ changed = FALSE
        /\ frozen = FALSE /\ blocked = {} /\ drained = FALSE

\* A game thread blocked on a frozen command acknowledges from its wait only with WaitAcks.
Pause(n) == /\ up = TRUE /\ marker = TRUE /\ n \notin ack
            /\ (n \notin blocked \/ WaitAcks)
            /\ held' = held \cup {n} /\ ack' = ack \cup {n}
            /\ UNCHANGED <<phase, marker, serving, up, changed, frozen, blocked, drained>>
\* The command freeze renews the pause ID, so every slot must acknowledge again.
Freeze == /\ up = TRUE /\ phase = "prepare" /\ ~frozen /\ ack = Nodes
          /\ frozen' = TRUE /\ ack' = {}
          /\ UNCHANGED <<phase, held, marker, serving, up, changed, blocked, drained>>
\* A plugin on a held game thread sends a global command, which waits out the freeze.
Block(n) == /\ frozen /\ n \in held /\ n \notin blocked
            /\ blocked' = blocked \cup {n}
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, drained>>
\* No pulse from a held game thread for the stall window: the Registry drains the node.
Stall(n) == /\ marker = TRUE /\ n \in held /\ n \notin ack /\ ~ENABLED Pause(n) /\ up = TRUE
            /\ drained' = TRUE
            /\ UNCHANGED <<phase, held, ack, marker, serving, up, changed, frozen, blocked>>
Cut == /\ up = TRUE /\ phase = "prepare" /\ frozen /\ ack = Nodes
       /\ phase' = "recover" /\ changed' = TRUE
       /\ up' = ~Gateway /\ serving' = Gateway /\ ack' = {}
       /\ UNCHANGED <<marker, held, frozen, blocked, drained>>
Crash == /\ up = TRUE /\ marker = TRUE /\ up' = FALSE /\ ack' = {}
         /\ phase' = "recover" /\ UNCHANGED <<held, serving, marker, changed, frozen, blocked, drained>>
Boot == /\ up = FALSE /\ up' = TRUE
        /\ UNCHANGED <<phase, held, ack, marker, serving, changed, frozen, blocked, drained>>
Promote == /\ up = TRUE /\ serving = FALSE /\ serving' = TRUE
           /\ UNCHANGED <<phase, held, ack, marker, up, changed, frozen, blocked, drained>>
\* The thaw answers every waiting command.
Finish == /\ up = TRUE /\ serving = TRUE /\ marker = TRUE
          /\ (phase = "prepare" \/ (phase = "recover" /\ ack = Nodes))
          /\ marker' = FALSE /\ phase' = "done" /\ ack' = {}
          /\ frozen' = FALSE /\ blocked' = {}
          /\ UNCHANGED <<held, serving, up, changed, drained>>
Resume(n) == /\ marker = FALSE /\ n \in held /\ held' = held \ {n}
             /\ UNCHANGED <<phase, ack, marker, serving, up, changed, frozen, blocked, drained>>
Next == Freeze \/ Cut \/ Crash \/ Boot \/ Promote \/ Finish
        \/ (\E n \in Nodes: Pause(n) \/ Block(n) \/ Stall(n) \/ Resume(n))
Spec == Init /\ [][Next]_v /\ SF_v(Boot) /\ SF_v(Promote) /\ SF_v(Finish)
        /\ (\A n \in Nodes: SF_v(Pause(n)) /\ WF_v(Resume(n)))
        /\ <>[]up
Barrier == changed /\ marker = TRUE => held = Nodes
SafeRelease == ~marker => serving /\ up = TRUE
Fresh == ack \subseteq held
NoStallDrain == ~drained
EventuallyResumes == <>(~marker /\ held = {})
=============================================================================
