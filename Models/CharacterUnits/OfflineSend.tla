----------------------------- MODULE OfflineSend -----------------------------
(* SE-2940: a retiring node's row of an offline player's body alone. The    *)
(* Gateway asks the node to send the live body (character-send), and loads  *)
(* the Registry's save on the receiver only when no node holds the body.    *)
EXTENDS Naturals
CONSTANTS SaveFirst,    \* TRUE: the save moves at once and the source closes its copy unsaved
          ReportDeaths, \* TRUE: a node reports the body of an offline player that died there
          WaitHeard     \* TRUE: the fallback waits for a newer heartbeat of every serving node
VARIABLES where, version, dead, save, row, asked, heard, arrived
vars == <<where, version, dead, save, row, asked, heard, arrived>>

\* "source": as the row says. "other": aboard a unit that left, its new node has not reported it yet.
\* "lost": on no node, only the save is left.
Init == /\ where \in {"source", "other", "lost"}
        /\ version = 0 /\ save = 0 /\ dead = FALSE /\ row = "source"
        /\ asked = FALSE /\ heard = FALSE /\ arrived = "none"

\* It falls, is hit, burns oxygen.
Change == /\ where = "source" /\ ~dead /\ arrived = "none" /\ version < 2 /\ version' = version + 1
          /\ UNCHANGED <<where, dead, save, row, asked, heard, arrived>>
Die == /\ where = "source" /\ ~dead /\ arrived = "none" /\ dead' = TRUE
       /\ UNCHANGED <<where, version, save, row, asked, heard, arrived>>
ReportSource == /\ where = "source" /\ arrived = "none"
                /\ row' = IF dead /\ ReportDeaths THEN "dead" ELSE row
                /\ save' = IF dead THEN save ELSE version
                /\ UNCHANGED <<where, version, dead, asked, heard, arrived>>
HeardAll == /\ asked /\ ~heard /\ heard' = TRUE
            /\ row' = IF where = "other" THEN "other" ELSE IF dead /\ ReportDeaths THEN "dead" ELSE row
            /\ UNCHANGED <<where, version, dead, save, asked, arrived>>

Open == arrived = "none" /\ row = "source"
SendLive == /\ Open /\ ~SaveFirst /\ where = "source" /\ ~dead
            /\ arrived' = "live"
            /\ UNCHANGED <<where, version, dead, save, row, asked, heard>>
Refused == /\ Open /\ ~SaveFirst /\ ~asked
           /\ where # "source" \/ dead
           /\ asked' = TRUE
           /\ UNCHANGED <<where, version, dead, save, row, heard, arrived>>
LoadSave == /\ Open
            /\ \/ SaveFirst
               \/ /\ asked /\ (WaitHeard => heard)
                  /\ where # "source" \/ dead
            /\ arrived' = "save"
            /\ UNCHANGED <<where, version, dead, save, row, asked, heard>>

Next == Change \/ Die \/ ReportSource \/ HeardAll \/ SendLive \/ Refused \/ LoadSave
Spec == Init /\ [][Next]_vars
        /\ WF_vars(HeardAll) /\ WF_vars(ReportSource) /\ WF_vars(SendLive) /\ WF_vars(Refused)
        /\ WF_vars(LoadSave)

NoRollback == arrived = "save" /\ ~dead => where # "source" \/ save = version
DeadStaysDead == ~(dead /\ arrived # "none")
OneBody == ~(arrived = "save" /\ where = "other")
LostBodyMoves == (where = "lost") ~> (arrived = "save")
=============================================================================
