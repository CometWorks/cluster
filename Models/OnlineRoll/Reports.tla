----------------------------- MODULE Reports -------------------------------
EXTENDS Naturals, Sequences
CONSTANT Coalesce
VARIABLES last, queued, reported, commands
vars == <<last, queued, reported, commands>>
Init == /\ last = 0 /\ queued = <<>> /\ reported = 0 /\ commands = 0
Report(x) ==
    /\ reported < 3
    /\ reported' = reported + 1
    /\ queued' = IF Coalesce /\ last = x THEN queued ELSE Append(queued,x)
    /\ last' = x /\ UNCHANGED commands
Command ==
    /\ commands < 2 /\ commands' = commands + 1
    /\ queued' = Append(queued,0)
    /\ UNCHANGED <<last, reported>>
Next == Command \/ Report(1) \/ Report(2) \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
States == SelectSeq(queued,LAMBDA x : x # 0)
Accurate == /\ Len(queued) - Len(States) = commands
            /\ last # 0 => States[Len(States)] = last
Distinct == \A i \in 2..Len(States) : States[i] # States[i-1]
=============================================================================
