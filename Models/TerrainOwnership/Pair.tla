-------------------------------- MODULE Pair --------------------------------
EXTENDS Naturals

CONSTANTS MaxCrashes, CompareHead, RequireBoth, MatchRecovery, Preflight
Holders == 1..2
Workers == 0..2  \* Coordinator and the two holders.
Steps == 1..4    \* Cut, transfer, reset, pin. Each has one immutable manifest hash.
Heads == 0..4
Unread == 5
Sibling == 6  \* A different hash for the same parent as the outstanding request.
VARIABLES disk, sent, ack, visible, up, crashes
vars == <<disk, sent, ack, visible, up, crashes>>

Init ==
    /\ disk = <<0,0>> /\ sent={} /\ ack=0 /\ visible=0
    /\ up=Workers /\ crashes=0

\* The caller retains the exact request across a crash or a lost response.
Begin ==
    /\ 0 \in up /\ ack<4 /\ visible=ack /\ ack+1 \notin sent
    /\ sent'=sent \cup {ack+1} /\ visible'=Unread
    /\ UNCHANGED <<disk, ack, up, crashes>>

\* Head i already means success. Any earlier request remains available for delayed delivery.
Commit(h,i) ==
    /\ h \in up /\ i \in sent /\ (disk[h]=i-1 \/ ~CompareHead)
    /\ disk'=[disk EXCEPT ![h]=i]
    /\ UNCHANGED <<sent, ack, visible, up, crashes>>

\* After a partial commit the retry comes to the lagging holder first. Its own
\* parent check passes, even if the request differs from the one its peer stored.
ConflictingRetry(h) ==
    /\ up=Workers /\ ack+1 \in sent /\ disk[h]=ack
    /\ \E k \in Holders : disk[k]=ack+1
    /\ (~Preflight \/ (\A k \in Holders : disk[k] \in {ack,Sibling}))
    /\ disk'=[disk EXCEPT ![h]=Sibling]
    /\ UNCHANGED <<sent, ack, visible, up, crashes>>

Confirm ==
    /\ up=Workers /\ ack+1 \in sent
    /\ IF RequireBoth THEN \A h \in Holders : disk[h]=ack+1
                      ELSE \E h \in Holders : disk[h]=ack+1
    /\ ack'=ack+1 /\ visible'=ack'
    /\ UNCHANGED <<disk, sent, up, crashes>>

\* Read the manifest only from an agreeing pair. Never pick the newer side of a split.
Recover ==
    /\ up=Workers /\ visible=Unread
    /\ (disk[1]=disk[2] \/ ~MatchRecovery)
    /\ visible' \in {disk[1],disk[2]}
    /\ UNCHANGED <<disk, sent, ack, up, crashes>>

Crash(n) ==
    /\ n \in up /\ crashes<MaxCrashes
    /\ up'=up \ {n} /\ crashes'=crashes+1 /\ visible'=Unread
    /\ UNCHANGED <<disk, sent, ack>>

Restart(n) ==
    /\ n \notin up /\ up'=up \cup {n}
    /\ UNCHANGED <<disk, sent, ack, visible, crashes>>

Next ==
    \/ Begin \/ Confirm \/ Recover
    \/ \E n \in Workers : Crash(n) \/ Restart(n)
    \/ \E h \in Holders : ConflictingRetry(h)
    \/ \E h \in Holders : \E i \in Steps : Commit(h,i)
Spec == Init /\ [][Next]_vars
FairSpec ==
    /\ Spec /\ WF_vars(Confirm) /\ WF_vars(Recover)
    /\ \A n \in Workers : WF_vars(Restart(n))
    /\ \A h \in Holders : \A i \in Steps : WF_vars(Commit(h,i))

TypeOK ==
    /\ disk \in [Holders -> Heads \cup {Sibling}] /\ sent \subseteq Steps
    /\ ack \in Heads /\ visible \in Heads \cup {Unread}
    /\ up \subseteq Workers /\ crashes \in 0..MaxCrashes
NoFork == \A h \in Holders : disk[h] # Sibling
Durable == \A h \in Holders : disk[h]>=ack
ConsistentRead ==
    [][visible'=Unread \/ visible'=visible \/ (\A h \in Holders : disk'[h]=visible')]_vars
NeverRewind == [][\A h \in Holders : disk'[h]>=disk[h]]_vars
Completes == <>[](up=Workers /\ ack+1 \notin sent /\ visible=ack)
=============================================================================
