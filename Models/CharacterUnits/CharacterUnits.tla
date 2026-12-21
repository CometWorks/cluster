---------------------------- MODULE CharacterUnits ----------------------------
(***************************************************************************)
(* A player's character as a unit of its own (SE-2837, SE-2940): no       *)
(* partition holds it. The body lives on one node: the node of the unit   *)
(* (the carrier) it sits in or stands on, or, alone, the node it is on.   *)
(* The Registry keeps a character unit row per client and routes the      *)
(* client's session by it. The carrier's flip carries the body to the     *)
(* flip's target, and the Gateway moves the session after it (SE-2861).   *)
(*                                                                         *)
(* The carrier's own ownership protocol (grant, T, end marker, probe) is  *)
(* GhostFlip's; here it is abstracted to its outcomes: stopped at T, then *)
(* started on the target or resumed on the source, unloaded and loaded,   *)
(* and reassigned after a node loss. One client, one carrier.             *)
(*                                                                         *)
(* README.md maps the variables and actions to the code.                  *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Nodes,          \* nodes (model values)
    First,          \* the node that holds the body and the carrier at the start
    MaxFlips,       \* carrier flips placement may start
    MaxUnloads,     \* carrier unloads
    MaxCrashes,     \* node processes lost
    MaxDeaths,      \* deaths of the player
    MaxLogoffs,     \* log-offs of the player
    MaxLosses,      \* body reports lost
    MaxHops,        \* moves of an online body alone to the node of a unit it nears
    HoldMovingJoin, \* TRUE: a join waits while the body is in a flip's final state
    MarkSent,       \* TRUE: a node that sent the body away at T keeps the session until the Gateway moves it,
                    \* instead of treating the player as bodyless (vanilla's respawn screen)
    HoldStaleJoin,  \* TRUE: a join waits until the Registry has heard of the body since the client's last session
                    \* ended (the node reports a leaving client's body at once)
    WaitResumed,    \* TRUE: a join loads a body alone from its save only once the units of the lost node it was on
                    \* run elsewhere (one of them may have taken the body along)
    MaxSends,       \* SE-2943: sends of a body alone by the Gateway (a drain, a region move)
    HoldSendJoin    \* Proposed (SE-2943): a join waits while the Gateway sends the body alone, and after it until
                    \* the target reported the body (like HoldStaleJoin after a logoff). FALSE: the join is held
                    \* only while the row says the body is in transit (the source's report)

ASSUME /\ First \in Nodes
       /\ {MaxFlips, MaxUnloads, MaxCrashes, MaxDeaths, MaxLogoffs, MaxLosses, MaxHops} \subseteq Nat
       /\ {HoldMovingJoin, MarkSent, HoldStaleJoin, WaitResumed, HoldSendJoin} \subseteq BOOLEAN
       /\ MaxSends \in Nat

None == "none"
Offline == "offline"
Transit == "transit"   \* the body is in the carrier's final state, between the source's stop and the target's start
Saved == "saved"       \* the body is in the carrier's auto-save (an offline carrier)
Gone == "gone"         \* dead: no body (a corpse is not the player's body)
Kept == "kept"         \* only in the Registry's save of the body alone: its node was lost
NoReport == [node |-> "none", moves |-> 0, dead |-> FALSE, alone |-> FALSE, transit |-> FALSE]
NoSend == [from |-> "none", to |-> "none"]

VARIABLES
    alive,      \* node -> process is up
    carrier,    \* the carrier unit: owner (a node or Offline), grant target (None without), stopped (in a flip past T)
    body,       \* where the body is: a node, Transit, Saved or Gone
    mode,       \* "seated" or "standing" on the carrier (rides its flips), "alone" (does not)
    moves,      \* counts the body's moves (and its death and respawn); the stale-join hold compares reports by it
    online,     \* the client is connected
    session,    \* the node the client's session is attached to, None while offline
    left,       \* the move count when the client's last session ended (HoldStaleJoin)
    sent,       \* node -> it stopped the carrier with this body aboard and still has the session (MarkSent)
    row,        \* the Registry's character unit row: node, the move count of the report it took, dead, alone
    saved,      \* the Registry holds a save of the body alone (CharacterSaves); a death report drops it
    hopping,    \* the node a hop of the body alone goes to, None without one
    hopFrom,    \* the node a hop of the body alone leaves
    hopped,     \* the move count a hop left the body at: the source reported the body in transit until then
    heard,      \* the nodes whose heartbeat (all the bodies it holds) the Registry took since the last node loss
    reports,    \* node -> its latest body report on the wire ([node, moves, dead, alone]), or NoReport; a newer one
                \* replaces it; a report of a body alone carries its save
    forked,     \* a node gave the client a fresh body while its body was elsewhere: the bug this model hunts
    budget,     \* what the environment has left: flips, unloads, crashes, deaths, logoffs, losses, hops, sends
    send        \* SE-2943: the Gateway's send of the body alone, from the source to the target (NoSend without)

vars == <<alive, carrier, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget,
          send>>

Alive == {n \in Nodes : alive[n]}
\* Only physical cockpit occupants are seated. A remote control can report the same pilot elsewhere.
Aboard == mode \in {"seated", "standing"}

Init ==
    /\ alive = [n \in Nodes |-> TRUE]
    /\ carrier = [owner |-> First, grant |-> None, stopped |-> FALSE]
    /\ body = First
    /\ mode \in {"seated", "standing", "alone"}
    /\ moves = 0
    /\ online = TRUE
    /\ session = First
    /\ left = 0
    /\ sent = [n \in Nodes |-> FALSE]
    /\ row = [node |-> First, moves |-> 0, dead |-> FALSE, alone |-> mode = "alone", transit |-> FALSE]
    /\ saved = (mode = "alone")
    /\ heard = Nodes
    /\ hopping = None
    /\ hopped = 0
    /\ hopFrom = None
    /\ reports = [n \in Nodes |-> NoReport]
    /\ forked = FALSE
    /\ budget = [flips |-> MaxFlips, unloads |-> MaxUnloads, crashes |-> MaxCrashes,
                 deaths |-> MaxDeaths, logoffs |-> MaxLogoffs, losses |-> MaxLosses, hops |-> MaxHops,
                 sends |-> MaxSends]
    /\ send = NoSend

Spend(k) == budget' = [budget EXCEPT ![k] = @ - 1]

--------------------------------------------------------------------------
(* The carrier: GhostFlip's outcomes. Placement grants and unloads it by  *)
(* the normal rules whoever is aboard (SE-2940 drops the pilot wait).     *)

Grant(t) ==
    /\ budget.flips > 0
    /\ carrier.owner \in Alive /\ carrier.grant = None
    /\ t \in Alive /\ t # carrier.owner
    /\ carrier' = [carrier EXCEPT !.grant = t]
    /\ Spend("flips")
    /\ UNCHANGED <<alive, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, send>>

\* T: the source stops; a body aboard leaves with the final state. The source captured the client's state.
Stop ==
    /\ carrier.grant # None /\ ~carrier.stopped /\ carrier.owner \in Alive
    /\ carrier' = [carrier EXCEPT !.stopped = TRUE]
    /\ IF Aboard /\ body = carrier.owner
       THEN /\ body' = Transit
            /\ moves' = moves + 1
            /\ sent' = [sent EXCEPT ![carrier.owner] = MarkSent /\ session = carrier.owner]
       ELSE UNCHANGED <<body, moves, sent>>
    /\ UNCHANGED <<alive, mode, online, session, left, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* The target starts on the end marker: the body is a real entity there.
Start ==
    /\ carrier.stopped /\ carrier.grant \in Alive
    /\ carrier' = [owner |-> carrier.grant, grant |-> None, stopped |-> FALSE]
    /\ IF body = Transit /\ send = NoSend
       THEN /\ body' = carrier.grant
            /\ moves' = moves + 1
       ELSE UNCHANGED <<body, moves>>
    /\ heard' = {}
    /\ UNCHANGED <<alive, mode, online, session, left, sent, row, saved, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* The probe found the target never started (it was lost): the source resumes from its stopped copy, body included.
Resume ==
    /\ carrier.stopped /\ carrier.owner \in Alive
    /\ carrier.grant \notin Alive
    /\ carrier' = [owner |-> carrier.owner, grant |-> None, stopped |-> FALSE]
    /\ IF body = Transit /\ send = NoSend
       THEN /\ body' = carrier.owner
            /\ moves' = moves + 1
       ELSE UNCHANGED <<body, moves>>
    /\ sent' = IF send = NoSend THEN [sent EXCEPT ![carrier.owner] = FALSE] ELSE sent
    /\ heard' = {}
    /\ UNCHANGED <<alive, mode, online, session, left, row, saved, hopping, hopped, hopFrom, reports, forked, budget, send>>

Withdraw ==
    /\ carrier.grant # None /\ ~carrier.stopped
    /\ carrier' = [carrier EXCEPT !.grant = None]
    /\ UNCHANGED <<alive, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* A heartbeat can run after OnUnload changed the role to Parked but before ParkUnit closes the grids.
\* A body still aboard stays with the carrier. Its last report must not create a lone body save.
ParkReport == UNCHANGED <<row, saved>>
LostCarrierReport ==
    IF Aboard /\ body = carrier.owner
    THEN /\ row' = [row EXCEPT !.alone = TRUE]
         /\ saved' = TRUE
    ELSE UNCHANGED <<row, saved>>

\* Placement unloads a carrier nobody online is near: an online player aboard keeps it loaded. An unload comes after
\* the unit's idle time (minutes), so the Registry has had the heartbeats that name a body aboard.
Unload ==
    /\ budget.unloads > 0
    /\ carrier.owner \in Alive /\ carrier.grant = None
    /\ ~(online /\ Aboard /\ body = carrier.owner)
    /\ Aboard /\ body = carrier.owner => row.node = body /\ ~row.alone
    /\ carrier' = [carrier EXCEPT !.owner = Offline]
    /\ IF Aboard /\ body = carrier.owner
       THEN /\ body' = Saved
            /\ moves' = moves + 1
       ELSE UNCHANGED <<body, moves>>
    /\ Spend("unloads")
    /\ ParkReport
    /\ UNCHANGED <<alive, mode, online, session, left, sent, heard, hopping, hopped, hopFrom, reports, forked, send>>

\* A load on demand: placement, a join of a player whose body is in the carrier's save, or a respawn's summons.
Load(n) ==
    /\ carrier.owner = Offline /\ n \in Alive
    /\ carrier' = [carrier EXCEPT !.owner = n]
    /\ IF body = Saved
       THEN /\ body' = n
            /\ moves' = moves + 1
       ELSE UNCHANGED <<body, moves>>
    /\ heard' = {}
    /\ UNCHANGED <<alive, mode, online, session, left, sent, row, saved, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* A node is lost. Its units resume on a live node from their saves: the carrier, with a body aboard, seated or
\* standing, online or not (SE-2947: GhostGrids.KeepsLoose; before, a standing online player's body was not saved). A body in
\* transit resumes with the carrier on whichever side is left (GhostFlip). A body alone is left in the Registry's
\* save of it (a join loads it), or is lost without one: the player respawns, which is no fork.
Crash(n) ==
    /\ budget.crashes > 0 /\ alive[n] /\ Cardinality(Alive) > 1
    /\ \E m \in Alive \ {n} :
        /\ alive' = [alive EXCEPT ![n] = FALSE]
        /\ carrier' =
              IF carrier.owner = n THEN [owner |-> m, grant |-> None, stopped |-> FALSE]
              ELSE IF carrier.grant = n THEN [carrier EXCEPT !.grant = None, !.stopped = FALSE]
              ELSE carrier
        \* SE-2943: a body sent alone is lost with its source before it arrived (the target never had it).
        /\ IF (body = n /\ ~Aboard) \/ (body = Transit /\ send.from = n)
           THEN /\ body' = IF saved THEN Kept ELSE Gone
                /\ moves' = moves + 1
           ELSE IF body = n \/ (body = Transit /\ send.from = "none"
                                 /\ (carrier.owner = n \/ carrier.grant = n))
           THEN /\ body' = IF body = Transit /\ carrier.owner # n THEN carrier.owner ELSE m
                /\ moves' = moves + 1
           ELSE UNCHANGED <<body, moves>>
        /\ session' = IF session = n THEN None ELSE session
        /\ online' = (online /\ session # n)
        /\ left' = IF session = n THEN moves' ELSE left
        \* The carrier's resume ends the sent mark of a body aboard; a body sent alone keeps its own (Sent per client).
        /\ sent' = IF carrier.grant = n /\ carrier.owner \in Nodes /\ send = NoSend
                   THEN [sent EXCEPT ![n] = FALSE, ![carrier.owner] = FALSE]
                   ELSE [sent EXCEPT ![n] = FALSE]
    /\ heard' = {}
    /\ hopping' = IF body = n THEN None ELSE hopping
    \* The Registry drops a heartbeat of an old epoch: a lost node's reports on their way count no more.
    /\ reports' = [reports EXCEPT ![n] = NoReport]
    /\ Spend("crashes")
    /\ send' = IF send.from = n THEN NoSend ELSE send
    /\ UNCHANGED <<mode, row, saved, hopped, hopFrom, forked>>

--------------------------------------------------------------------------
(* The body: board, sit, leave the carrier, die, respawn.                 *)

\* Walking onto the carrier, sitting down or getting up: the player does it, where the carrier is simulated. A
\* logged-off body stays as it is.
Board ==
    /\ online /\ session = body /\ body \in Alive /\ carrier.owner = body /\ ~carrier.stopped
    /\ mode' \in {"seated", "standing"} \ {mode}
    /\ UNCHANGED <<alive, carrier, body, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* An online body alone nears the carrier simulated on another node, and placement leaves the carrier there: the
\* Gateway moves the body to the carrier's owner. HopStart: the source keeps the session as sent
\* (/cluster/character-hop). HopDone: release, arrive, bind, switch the session, then drop the source's copy, which
\* exists until then. HopFail: the target is gone or the body boarded, so the source keeps the body. Nothing
\* else moves a body alone between nodes: placement brings units to it instead.
HopStart ==
    /\ budget.hops > 0 /\ hopping = None /\ send = NoSend
    /\ online /\ session = body /\ body \in Alive /\ ~Aboard
    /\ carrier.owner \in Alive /\ carrier.owner # body /\ carrier.grant = None /\ ~carrier.stopped
    /\ hopping' = carrier.owner
    /\ hopFrom' = body
    /\ sent' = [sent EXCEPT ![body] = TRUE]
    /\ Spend("hops")
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, row, saved, heard, hopped, reports, forked, send>>

HopDone ==
    /\ hopping \in Alive /\ body \in Alive /\ hopping # body /\ ~Aboard
    /\ body' = hopping
    /\ moves' = moves + 1
    /\ session' = IF online THEN hopping ELSE session
    /\ sent' = [sent EXCEPT ![hopFrom] = FALSE]
    /\ hopping' = None
    /\ hopped' = moves + 1
    /\ UNCHANGED <<alive, carrier, mode, online, left, row, saved, heard, hopFrom, reports, forked, budget, send>>

HopFail ==
    \* The target is gone, or the body sat down, died or moved meanwhile: the source refuses the release (or the Gateway
    \* cancels the hop) and keeps what it has.
    /\ hopping # None
    /\ hopping \notin Alive \/ Aboard \/ body \notin Alive \/ body = hopping
    /\ hopping' = None
    \* A flip that took the body at T has made the source's entry its own (AtStop replaces a hop's).
    /\ sent' = IF body = Transit \/ (body \in Nodes /\ body # hopFrom)
               THEN sent
               ELSE [sent EXCEPT ![hopFrom] = FALSE]
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, row, saved, heard, hopped, hopFrom, reports, forked, budget, send>>

LeaveCarrier ==
    /\ online /\ session = body /\ body \in Alive /\ Aboard /\ ~carrier.stopped
    /\ mode' = "alone"
    /\ UNCHANGED <<alive, carrier, body, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

Die ==
    /\ budget.deaths > 0 /\ online /\ body \in Alive /\ session = body
    /\ body' = Gone
    /\ moves' = moves + 1
    /\ Spend("deaths")
    /\ UNCHANGED <<alive, carrier, mode, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, send>>

\* A respawn at the carrier's medical room is local on the node simulating it (the unit was summoned there, or
\* the spawn point preview moved the session to the carrier's owner, SE-2936); a pod or a suit respawn makes a
\* body alone on the session's node.
Respawn ==
    /\ online /\ body = Gone /\ session \in Alive
    /\ \/ /\ carrier.owner = session /\ ~carrier.stopped
          /\ mode' = "standing"
       \/ mode' = "alone"
    /\ body' = session
    /\ moves' = moves + 1
    /\ UNCHANGED <<alive, carrier, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* SE-2936: the spawn point preview of a carrier simulated elsewhere moves the dead client to the carrier's owner.
PreviewSwitch ==
    /\ online /\ body = Gone /\ session \in Alive
    /\ carrier.owner \in Alive /\ carrier.owner # session /\ ~carrier.stopped
    /\ session' = carrier.owner
    /\ sent' = [n \in Nodes |-> FALSE]
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, left, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* A respawn at the medical room of an offline carrier summons it to the player's node.
Summon ==
    /\ online /\ body = Gone /\ session \in Alive /\ carrier.owner = Offline
    /\ carrier' = [carrier EXCEPT !.owner = session]
    /\ UNCHANGED <<alive, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

--------------------------------------------------------------------------
(* Reports and the Registry's row.                                        *)

\* The node holding the body (or the session of a dead player) reports it in its heartbeat.
\* SE-2943: a node that sent a body alone reports it in transit until the Gateway drops it there.
SentFrom(n) == body = Transit /\ send.from = n
BodyReport(n) == [node |-> n, moves |-> moves, dead |-> body = Gone, alone |-> ~Aboard, transit |-> SentFrom(n)]
Report(n) ==
    /\ alive[n]
    \* A body on its hop away is reported in transit, which holds the joins (HoldMovingJoin): no row of its own.
    /\ ~(hopping # None /\ body = n)
    /\ \/ body = n
       \/ body = Gone /\ session = n
       \/ SentFrom(n)
    /\ reports[n] # BodyReport(n)
    /\ reports' = [reports EXCEPT ![n] = BodyReport(n)]
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, forked, budget, send>>

RegOnReport ==
    \E n \in Nodes :
        LET r == reports[n] IN
        /\ r # NoReport
        /\ reports' = [reports EXCEPT ![n] = NoReport]
        /\ row' = [node |-> r.node, moves |-> r.moves, dead |-> r.dead, alone |-> r.alone, transit |-> r.transit]
        /\ saved' = IF r.dead THEN FALSE ELSE IF r.alone THEN TRUE ELSE saved
        /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, sent, heard, hopping, hopped, hopFrom, forked, budget, send>>

\* A whole heartbeat: the node's list of every body it holds (or its dead player's, or one it sent away at T, as
\* in transit), in one message.
Hear(n) ==
    /\ alive[n] /\ n \notin heard
    /\ heard' = heard \cup {n}
    /\ IF body = n \/ (body = Gone /\ session = n) \/ (body = Transit /\ send = NoSend /\ carrier.owner = n)
          \/ SentFrom(n)
       THEN /\ row' = BodyReport(n)
            /\ saved' = IF body = Gone THEN FALSE ELSE IF ~Aboard THEN TRUE ELSE saved
       ELSE UNCHANGED <<row, saved>>
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, sent, hopping, hopped, hopFrom, reports, forked, budget, send>>

LoseReport ==
    /\ budget.losses > 0
    /\ \E n \in Nodes : reports[n] # NoReport /\ reports' = [reports EXCEPT ![n] = NoReport]
    /\ Spend("losses")
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, forked, send>>

--------------------------------------------------------------------------
(* The client and the Gateway.                                            *)

\* The Registry's route of a joining client. A body aboard the carrier is wherever the carrier is simulated, so
\* it follows the carrier's owner whatever the row still says; a join waits while that carrier is in a flip
\* (HoldMovingJoin) or offline (and loads it). Otherwise the row's node. HoldStaleJoin: the row must have heard
\* of the body since the client's last session ended.
Route ==
    IF HoldStaleJoin /\ row.moves < left THEN None
    ELSE IF row.dead THEN row.node
    \* SE-2943: a body alone on its way: the row's transit (the source's report), or the Gateway's send itself
    ELSE IF HoldMovingJoin /\ (row.transit \/ (HoldSendJoin /\ send.from # "none")) THEN None
    ELSE IF Aboard /\ carrier.owner = Offline THEN None
    ELSE IF HoldMovingJoin /\ Aboard /\ (carrier.stopped \/ body = Transit) THEN None
    \* A hop: the source reports the body in transit from HopStart until the target's report replaces the row.
    ELSE IF HoldMovingJoin /\ (hopping # None \/ row.moves < hopped) THEN None
    ELSE IF Aboard /\ body # Transit THEN carrier.owner
    ELSE row.node

JoinRouted ==
    /\ ~online /\ Route \in Alive
    /\ online' = TRUE
    /\ session' = Route
    /\ UNCHANGED <<alive, carrier, body, mode, moves, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* A join of a player whose body is in an offline carrier loads it, and waits.
JoinLoads ==
    /\ ~online /\ Aboard /\ carrier.owner = Offline /\ ~row.dead
    /\ \E n \in Nodes : Load(n)

\* A dead player whose row names a lost node joins anywhere: it has no body to go back to.
JoinDeadAnywhere ==
    /\ ~online /\ row.dead /\ row.node \notin Alive /\ ~(HoldStaleJoin /\ row.moves < left)
    /\ \E n \in Alive : session' = n
    /\ online' = TRUE
    /\ UNCHANGED <<alive, carrier, body, mode, moves, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* A join whose body alone was on a lost node: the Registry loads the save on a live node and routes the client
\* there. A body that was really aboard a carrier of that node resumed with it elsewhere; WaitResumed waits for
\* that, and HoldStaleJoin for that node's report of it. Without a save, the client joins anywhere (vanilla gives
\* it a fresh body: its old one is lost).
JoinFromSave ==
    /\ ~online /\ ~row.dead /\ row.alone /\ row.node \notin Alive
    /\ ~(HoldStaleJoin /\ row.moves < left)
    /\ ~(HoldMovingJoin /\ row.transit)     \* ResolveCharacterRoute: a row in transit is busy first
    /\ WaitResumed => carrier.grant = None /\ carrier.owner # row.node /\ Alive \subseteq heard
    /\ \E n \in Alive :
        /\ session' = n
        /\ IF saved
           \* A body that died on the lost node before its death reached the Registry comes back from the save: an
           \* accepted loss of one death (its corpse was lost with the node), not a second body.
           THEN /\ forked' = (forked \/ body \notin {Kept, Gone})
                /\ body' = n
                /\ moves' = moves + 1
           ELSE UNCHANGED <<body, moves, forked>>
    /\ online' = TRUE
    /\ UNCHANGED <<alive, carrier, mode, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, budget, send>>

Join == JoinRouted \/ JoinLoads \/ JoinDeadAnywhere \/ JoinFromSave

\* Logging off: the body stays where it is. With HoldStaleJoin the node reports it as the client leaves.
Logoff ==
    /\ budget.logoffs > 0 /\ online
    /\ online' = FALSE
    /\ session' = None
    /\ left' = moves
    /\ reports' = IF HoldStaleJoin /\ (body = session \/ body = Gone)
                  THEN [reports EXCEPT ![session] =
                           [node |-> session, moves |-> moves, dead |-> body = Gone, alone |-> ~Aboard,
                            transit |-> FALSE]]
                  ELSE reports
    /\ sent' = [n \in Nodes |-> FALSE]
    /\ Spend("logoffs")
    /\ UNCHANGED <<alive, carrier, body, mode, moves, row, saved, heard, hopping, hopped, hopFrom, forked, send>>

\* The Gateway moves a session to the node its row names once that node holds the body: the target adopts the
\* client only when the character exists there (adopt-ready), so a switch never lands where there is no body.
\* A dead client stays where it is.
Switch ==
    /\ online /\ session \in Alive /\ ~row.dead
    /\ row.node \in Alive /\ row.node # session
    /\ body = row.node
    /\ session' = row.node
    /\ sent' = [n \in Nodes |-> FALSE]
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, left, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget, send>>

\* Vanilla on the session's node: a player without a character there gets a fresh one (the respawn screen, or a
\* first spawn). That is a fork when the body is somewhere else, unless the node knows it sent the body away.
Bodyless ==
    /\ online /\ session \in Alive
    /\ body \notin {session, Gone}
    /\ ~sent[session]
    /\ ~forked
    /\ forked' = TRUE
    /\ UNCHANGED <<alive, carrier, body, mode, moves, online, session, left, sent, row, saved, heard, hopping, hopped, hopFrom, reports, budget, send>>

--------------------------------------------------------------------------
(* SE-2943: the Gateway sends a body alone (a drain, a region move).      *)

\* character-send: the node marks the body sent; an online player's session stays here until the Gateway moves it.
\* The Gateway runs one move of a body alone at a time: no send during a hop.
SendAlone(t) ==
    /\ budget.sends > 0 /\ send = NoSend /\ hopping = None
    /\ mode = "alone" /\ body \in Alive /\ t \in Alive /\ t # body
    /\ body' = Transit
    /\ moves' = moves + 1
    /\ sent' = [sent EXCEPT ![body] = MarkSent /\ session = body]
    /\ send' = [from |-> body, to |-> t]
    /\ Spend("sends")
    /\ UNCHANGED <<alive, carrier, mode, online, session, left, row, saved, heard, hopping, hopped, hopFrom, reports, forked>>

\* CarryBody: release on the source, arrive on the target, bind and switch the session there, drop on the source.
\* With HoldSendJoin the next join waits for the target's report of the body, as after a logoff.
\* A source relay can drain ordered traffic before DetachAck. Waiting stutters here; a timeout never acts as an ack.
Arrive ==
    /\ send # NoSend /\ body = Transit /\ alive[send.from] /\ alive[send.to]
    /\ body' = send.to
    /\ moves' = moves + 1
    /\ session' = IF online /\ session = send.from THEN send.to ELSE session
    /\ sent' = [n \in Nodes |-> FALSE]
    /\ send' = NoSend
    /\ left' = IF HoldSendJoin THEN moves + 1 ELSE left
    /\ UNCHANGED <<alive, carrier, mode, online, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget>>

\* A send that failed before the body arrived (the target is lost, a call failed): the source keeps the body.
KeepBody ==
    /\ send # NoSend /\ body = Transit /\ alive[send.from]
    /\ body' = send.from
    /\ moves' = moves + 1
    /\ sent' = [sent EXCEPT ![send.from] = FALSE]
    /\ send' = NoSend
    /\ UNCHANGED <<alive, carrier, mode, online, session, left, row, saved, heard, hopping, hopped, hopFrom, reports, forked, budget>>

Next ==
    \/ \E t \in Nodes : Grant(t) \/ SendAlone(t)
    \/ Arrive \/ KeepBody
    \/ Stop \/ Start \/ Resume \/ Withdraw \/ Unload
    \/ \E n \in Nodes : Load(n) \/ Crash(n) \/ Report(n) \/ Hear(n)
    \/ Board \/ HopStart \/ HopDone \/ HopFail \/ LeaveCarrier \/ Die \/ Respawn \/ PreviewSwitch \/ Summon
    \/ RegOnReport \/ LoseReport
    \/ Join \/ Logoff \/ Switch \/ Bodyless

Fairness ==
    /\ WF_vars(Start) /\ WF_vars(Resume) /\ WF_vars(Arrive \/ KeepBody)
    /\ \A n \in Nodes : SF_vars(Report(n)) /\ WF_vars(Hear(n))
    /\ SF_vars(RegOnReport)
    /\ SF_vars(Switch)
    /\ WF_vars(HopDone \/ HopFail)

Spec == Init /\ [][Next]_vars /\ Fairness

--------------------------------------------------------------------------
(* Properties.                                                            *)

TypeOK ==
    /\ carrier.owner \in Nodes \cup {Offline}
    /\ carrier.grant \in Nodes \cup {None}
    /\ body \in Nodes \cup {Transit, Saved, Gone, Kept}
    /\ mode \in {"seated", "standing", "alone"}
    /\ session \in Nodes \cup {None}
    /\ row.node \in Nodes
    /\ send.from \in Nodes \cup {"none"} /\ send.to \in Nodes \cup {"none"}

\* The player never gets a second body while the first one exists.
NoFork == ~forked

\* A body aboard the carrier is where the carrier is simulated (or in its final state, or its save).
BodyWithCarrier ==
    (Aboard /\ body \in Nodes) => (carrier.owner = body \/ carrier.stopped)

\* Once things settle, a connected player's session is on the node that holds the body.
SessionFollowsBody == <>[](online /\ body \in Nodes => session = body)

\* Once things settle, the Registry's row names the node that holds the body.
RowFollowsBody == <>[](body \in Nodes => row.node = body)

\* Once things settle, a player whose body was kept in a save has it back after joining.
KeptBodyReturns == [](body = Kept => <>(body \in Nodes \/ online = FALSE))

Symmetry == Permutations(Nodes \ {First})
=============================================================================
