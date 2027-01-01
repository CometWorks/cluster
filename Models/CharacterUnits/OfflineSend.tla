----------------------------- MODULE OfflineSend -----------------------------
(* SE-2940: a retiring node's row of an offline player's body alone. The    *)
(* Gateway asks the node to send the live body (character-send), and loads  *)
(* the Registry's save on the receiver only when no node holds the body.    *)
EXTENDS Naturals
CONSTANTS SaveFirst,    \* TRUE: the save moves at once and the source closes its copy unsaved
          ReportDeaths, \* TRUE: a node reports the body of an offline player that died there
          ReportRemovals, \* TRUE: and the one that a plugin or the game removed there (SE-3100)
          WaitHeard     \* TRUE: the fallback waits for a newer heartbeat of every serving node
VARIABLES where, version, dead, save, row, asked, heard, arrived
vars == <<where, version, dead, save, row, asked, heard, arrived>>

\* "source": as the row says. "other": aboard a unit that left, its new node has not reported it yet.
\* "lost": on no node, only the save is left. "removed": taken out of the world for good.
Init == /\ where \in {"source", "other", "lost"}
        /\ version = 0 /\ save = 0 /\ dead = FALSE /\ row = "source"
        /\ asked = FALSE /\ heard = FALSE /\ arrived = "none"

\* It falls, is hit, burns oxygen.
Change == /\ where = "source" /\ ~dead /\ arrived = "none" /\ version < 2 /\ version' = version + 1
          /\ UNCHANGED <<where, dead, save, row, asked, heard, arrived>>
Die == /\ where = "source" /\ ~dead /\ arrived = "none" /\ dead' = TRUE
       /\ UNCHANGED <<where, version, save, row, asked, heard, arrived>>
Remove == /\ where = "source" /\ ~dead /\ arrived = "none" /\ where' = "removed"
          /\ UNCHANGED <<version, dead, save, row, asked, heard, arrived>>
\* What the source reports last about a body that it had.
Ended == (dead /\ ReportDeaths) \/ (where = "removed" /\ ReportRemovals)
ReportSource == /\ where \in {"source", "removed"} /\ arrived = "none"
                /\ row' = IF Ended THEN "dead" ELSE row
                /\ save' = IF dead \/ where = "removed" THEN save ELSE version
                /\ UNCHANGED <<where, version, dead, asked, heard, arrived>>
HeardAll == /\ asked /\ ~heard /\ heard' = TRUE
            /\ row' = IF where = "other" THEN "other" ELSE IF Ended THEN "dead" ELSE row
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

Next == Change \/ Die \/ Remove \/ ReportSource \/ HeardAll \/ SendLive \/ Refused \/ LoadSave
Spec == Init /\ [][Next]_vars
        /\ WF_vars(HeardAll) /\ WF_vars(ReportSource) /\ WF_vars(SendLive) /\ WF_vars(Refused)
        /\ WF_vars(LoadSave)

NoRollback == arrived = "save" /\ ~dead => where # "source" \/ save = version
RemovedStaysGone == where = "removed" => arrived # "save"
DeadStaysDead == ~(dead /\ arrived # "none")
OneBody == ~(arrived = "save" /\ where = "other")
LostBodyMoves == (where = "lost") ~> (arrived = "save")
=============================================================================
