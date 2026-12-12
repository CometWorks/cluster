--------------------------- MODULE TerrainOwnership ---------------------------
EXTENDS Naturals

CONSTANTS MaxCrashes, HolderFence, Fenced, Atomic, PinBlocks, WaitForTerrain, Revoke
Nodes == 1..2
Cells == 1..2
Holders == 1..2
Groups == 1..5
Versions == 0..5
Epochs == 1..4

\* Split P, detach its cell to offline T, then wake and merge both cells into Q.
\* P runs on node 1, Q on node 2. A reset on T uses node 1 exclusively.
Owner(e) == CASE e=1 -> <<"P","P">> [] e=2 -> <<"P","Q">>
              [] e=3 -> <<"T","Q">> [] e=4 -> <<"Q","Q">>
Epoch(i) == <<1,2,2,3,4>>[i]
Box(i) == <<Cells,{1},{2},{1},Cells>>[i]
Node(e,c) == IF Owner(e)[c]="Q" THEN 2 ELSE 1
Writer(i) == Node(Epoch(i), CHOOSE c \in Box(i) : TRUE)
Pristine == <<0,0>>
Refs(v) == {v[c] : c \in Cells} \ {0}
Replace(v,i) == [c \in Cells |-> IF c \in Box(i) THEN i ELSE v[c]]

VARIABLES epoch, grants, view, sent, copies, current, pin, up, crashes, committedEver
vars == <<epoch, grants, view, sent, copies, current, pin, up, crashes, committedEver>>
Owned(n) == {c \in Cells : Node(epoch,c)=n}
Ready(n) == \A c \in Owned(n) : view[n][c]=current[c]
Outstanding == {i \in sent \ Refs(current) : Epoch(i)=epoch}

Init ==
    /\ epoch=1 /\ grants=[n \in Nodes |-> {}]
    /\ view=[n \in Nodes |-> Pristine] /\ sent={}
    /\ copies=[h \in Holders |-> {}] /\ current=Pristine /\ pin=Pristine
    /\ up=Nodes /\ crashes=0 /\ committedEver={}

\* Seal or abort the old generation. Only published references transfer.
Transfer ==
    /\ epoch < 4 /\ epoch'=epoch+1
    /\ grants'=IF Revoke THEN [n \in Nodes |-> {}] ELSE grants
    /\ UNCHANGED <<view, sent, copies, current, pin, up, crashes, committedEver>>

Install(n) ==
    /\ n \in up /\ view[n] # current
    /\ \E h \in up : Refs(current) \subseteq copies[h]
    /\ view'=[view EXCEPT ![n]=current]
    /\ UNCHANGED <<epoch, grants, sent, copies, current, pin, up, crashes, committedEver>>

Thaw(n) ==
    /\ n \in up /\ grants[n] # Owned(n)
    /\ (Ready(n) \/ ~WaitForTerrain)
    /\ grants'=[grants EXCEPT ![n]=Owned(n)]
    /\ UNCHANGED <<epoch, view, sent, copies, current, pin, up, crashes, committedEver>>

\* One unique edit per writer per epoch. Group 4 is a versioned return to pristine.
Send(i) ==
    /\ Epoch(i)=epoch /\ i \notin sent /\ Box(i) \subseteq grants[Writer(i)]
    /\ sent'=sent \cup {i}
    /\ UNCHANGED <<epoch, grants, view, copies, current, pin, up, crashes, committedEver>>

Store(h,i) ==
    /\ h \in up /\ i \in sent /\ i \notin copies[h]
    /\ (Epoch(i)=epoch \/ ~HolderFence)
    /\ copies'=[copies EXCEPT ![h]=@ \cup {i}]
    /\ UNCHANGED <<epoch, grants, view, sent, current, pin, up, crashes, committedEver>>

\* A delayed response can arrive even if both holders wrote before the transfer.
Publish(i) ==
    /\ i \in sent /\ i \notin Refs(current)
    /\ (Epoch(i)=epoch \/ ~Fenced)
    /\ \A h \in Holders : i \in copies[h]
    /\ current'=IF Atomic THEN Replace(current,i)
                ELSE [current EXCEPT ![CHOOSE c \in Box(i) : TRUE]=i]
    /\ committedEver'=committedEver \cup {i}
    /\ view'=IF Writer(i) \in up THEN [view EXCEPT ![Writer(i)]=Replace(@,i)] ELSE view
    /\ UNCHANGED <<epoch, grants, sent, copies, pin, up, crashes>>

Backup ==
    /\ pin=Pristine /\ current # Pristine /\ pin'=current
    /\ UNCHANGED <<epoch, grants, view, sent, copies, current, up, crashes, committedEver>>

Collect ==
    LET keep == Refs(current) \cup Outstanding \cup (IF PinBlocks THEN Refs(pin) ELSE {})
    IN copies'=[h \in Holders |-> copies[h] \cap keep]
    /\ UNCHANGED <<epoch, grants, view, sent, current, pin, up, crashes, committedEver>>

Crash(n) ==
    /\ n \in up /\ crashes<MaxCrashes /\ crashes'=crashes+1 /\ up'=up \ {n}
    /\ grants'=[grants EXCEPT ![n]={}] /\ view'=[view EXCEPT ![n]=Pristine]
    /\ UNCHANGED <<epoch, sent, copies, current, pin, committedEver>>

Recover(n) ==
    /\ n \notin up /\ up'=up \cup {n}
    /\ UNCHANGED <<epoch, grants, view, sent, copies, current, pin, crashes, committedEver>>

Next ==
    \/ Transfer \/ Backup \/ Collect
    \/ \E n \in Nodes : Install(n) \/ Thaw(n) \/ Crash(n) \/ Recover(n)
    \/ \E i \in Groups : Send(i) \/ Publish(i) \/ (\E h \in Holders : Store(h,i))

Spec == Init /\ [][Next]_vars
FairSpec ==
    /\ Spec
    /\ \A n \in Nodes : WF_vars(Recover(n)) /\ WF_vars(Install(n)) /\ WF_vars(Thaw(n))
    /\ \A i \in Groups : WF_vars(Publish(i)) /\ (\A h \in Holders : WF_vars(Store(h,i)))

TypeOK ==
    /\ epoch \in Epochs /\ grants \in [Nodes -> SUBSET Cells]
    /\ view \in [Nodes -> [Cells -> Versions]] /\ sent \subseteq Groups
    /\ copies \in [Holders -> SUBSET Groups] /\ current \in [Cells -> Versions]
    /\ pin \in [Cells -> Versions] /\ up \subseteq Nodes /\ crashes \in 0..MaxCrashes
    /\ committedEver \subseteq sent

OneWriter == grants[1] \cap grants[2]={}
Committed(c) == {i \in committedEver : c \in Box(i)}
NoLostCut == \A c \in Cells : \A i \in Committed(c) : current[c]>=i
NoResurrection == \A c \in Box(4) : 4 \in committedEver => current[c]>=4
CompleteGroup == \A i \in Refs(current) :
    \A c \in Box(i) : current[c]=i \/ (current[c] \in Committed(c) /\ current[c]>i)
Recoverable == \A h \in Holders : Refs(current) \cup Refs(pin) \subseteq copies[h]
SafeThaw == \A n \in Nodes : \A c \in grants[n] : view[n][c]=current[c]
FreshStore == [][\A h \in Holders : \A i \in copies'[h] \ copies[h] : Epoch(i)=epoch]_vars
FreshCommit == [][\A i \in Refs(current') \ Refs(current) : Epoch(i)=epoch]_vars
Progress ==
    <>[](up=Nodes /\ Outstanding={} /\ (\A n \in Nodes : grants[n]=Owned(n) /\ view[n]=current))
=============================================================================
