---------------------------- MODULE Maintenance ----------------------------
EXTENDS Naturals
CONSTANTS Nodes, Gateway
VARIABLES phase, held, ack, marker, serving, up, changed
v == <<phase, held, ack, marker, serving, up, changed>>

Init == /\ phase = "prepare" /\ held = {} /\ ack = {} /\ marker = TRUE
        /\ serving = TRUE /\ up = TRUE /\ changed = FALSE

Pause(n) == /\ up = TRUE /\ marker = TRUE /\ n \notin ack
            /\ held' = held \cup {n} /\ ack' = ack \cup {n}
            /\ UNCHANGED <<phase, marker, serving, up, changed>>
Cut == /\ up = TRUE /\ phase = "prepare" /\ ack = Nodes
       /\ phase' = "recover" /\ changed' = TRUE
       /\ up' = ~Gateway /\ serving' = Gateway /\ ack' = {}
       /\ UNCHANGED <<marker, held>>
Crash == /\ up = TRUE /\ marker = TRUE /\ up' = FALSE /\ ack' = {}
         /\ phase' = "recover" /\ UNCHANGED <<held, serving, marker, changed>>
Boot == /\ up = FALSE /\ up' = TRUE /\ UNCHANGED <<phase, held, ack, marker, serving, changed>>
Promote == /\ up = TRUE /\ serving = FALSE /\ serving' = TRUE
           /\ UNCHANGED <<phase, held, ack, marker, up, changed>>
Finish == /\ up = TRUE /\ serving = TRUE /\ marker = TRUE
          /\ (phase = "prepare" \/ (phase = "recover" /\ ack = Nodes))
          /\ marker' = FALSE /\ phase' = "done" /\ ack' = {}
          /\ UNCHANGED <<held, serving, up, changed>>
Resume(n) == /\ marker = FALSE /\ n \in held /\ held' = held \ {n}
             /\ UNCHANGED <<phase, ack, marker, serving, up, changed>>
Next == Cut \/ Crash \/ Boot \/ Promote \/ Finish \/ (\E n \in Nodes: Pause(n) \/ Resume(n))
Spec == Init /\ [][Next]_v /\ SF_v(Boot) /\ SF_v(Promote) /\ SF_v(Finish)
        /\ (\A n \in Nodes: SF_v(Pause(n)) /\ WF_v(Resume(n)))
        /\ <>[]up
Barrier == changed /\ marker = TRUE => held = Nodes
SafeRelease == ~marker => serving /\ up = TRUE
Fresh == ack \subseteq held
EventuallyResumes == <>(~marker /\ held = {})
=============================================================================
