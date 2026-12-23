------------------------------ MODULE FlipMail ------------------------------
(***************************************************************************)
(* Programmable block messages (IGC) sent to a unit while it flips from    *)
(* node A to node B, or while the flip is given back to A. One unit, one   *)
(* addressed block, one sending block that sends N messages in order.      *)
(* README.md, section "FlipMail".                                          *)
(***************************************************************************)
EXTENDS Naturals, Sequences

CONSTANTS
    N,            \* messages the sender sends, numbered 1..N in the order it sends them
    Senders,      \* where the sending block may be: "A" old owner, "B" target, "X" a third node
    Gate,         \* TRUE: the code. FALSE: the new owner delivers new messages without waiting
    LateArrival   \* TRUE: a message may be on its way to the old owner when that lets go (SE-2972)

VARIABLES
    at,         \* where the sending block is, chosen once
    phase,      \* "a": A simulates. "stopped". "b": B simulates. "back": A simulates again
    ready,      \* the addressed block's script is made on the node that simulates the unit
    released,   \* A was told the unit runs again (UnitReleased)
    next,       \* the next message the sender sends
    dir,        \* the node the sender's endpoint directory names for the block
    toA,        \* the sender node's outbox for A: one request at a time, so in order
    toB,        \* the sender node's outbox for B
    ab,         \* A's outbox for B: held messages sent on, and 0 for "that was all I held"
    holdA,      \* Hold.Queue on A
    queueB,     \* Hold.Queue on B: A's messages that wait for the script
    freshB,     \* Hold.Fresh on B: messages sent since B started the unit
    awaitB,     \* Hold.Awaiting on B: A's word has not arrived
    got         \* what the block's script received, in the order it received it

vars == <<at, phase, ready, released, next, dir, toA, toB, ab, holdA, queueB, freshB, awaitB, got>>

Init ==
    /\ at \in Senders
    /\ phase = "a"
    /\ ready = TRUE
    /\ released = FALSE
    /\ next = 1
    /\ dir = "A"
    /\ toA = <<>> /\ toB = <<>> /\ ab = <<>>
    /\ holdA = <<>> /\ queueB = <<>> /\ freshB = <<>>
    /\ awaitB = FALSE
    /\ got = <<>>

\* A takes a message for the block itself: it simulates the unit and nothing older waits.
LiveOnA == phase = "a" \/ (phase = "back" /\ ready /\ holdA = <<>>)

\* IgcDeliveryService.Waits: on B a new message stays behind A's word and behind what already waits.
Waits == awaitB \/ queueB # <<>> \/ freshB # <<>>

\* The sending block sends its next message. A block on A reaches the addressed block through the game's own
\* dispatch (MyMessageListenerPatch holds it for a stopped unit) or HoldLocal; one on B does once B started the
\* unit; every other send goes to the node the directory names (SendRemoteUnicast).
Send ==
    /\ next <= N
    /\ next' = next + 1
    /\ CASE at = "A" /\ LiveOnA ->
                got' = Append(got, next) /\ UNCHANGED <<holdA, freshB, toA, toB>>
         [] at = "A" /\ ~LiveOnA ->
                holdA' = Append(holdA, next) /\ UNCHANGED <<got, freshB, toA, toB>>
         [] at = "B" /\ phase = "b" /\ ready /\ ~Waits ->
                got' = Append(got, next) /\ UNCHANGED <<holdA, freshB, toA, toB>>
         [] at = "B" /\ phase = "b" /\ ~(ready /\ ~Waits) ->
                freshB' = Append(freshB, next) /\ UNCHANGED <<got, holdA, toA, toB>>
         [] at = "X" /\ dir = "B" ->
                toB' = Append(toB, next) /\ UNCHANGED <<got, holdA, freshB, toA>>
         [] OTHER ->
                toA' = Append(toA, next) /\ UNCHANGED <<got, holdA, freshB, toB>>
    /\ UNCHANGED <<at, phase, ready, released, dir, ab, queueB, awaitB>>

\* IgcDeliveryService.Deliver and Route on A.
RecvA ==
    /\ toA # <<>>
    /\ toA' = Tail(toA)
    /\ IF LiveOnA
       THEN got' = Append(got, Head(toA)) /\ UNCHANGED holdA
       ELSE holdA' = Append(holdA, Head(toA)) /\ UNCHANGED got
    /\ UNCHANGED <<at, phase, ready, released, next, dir, toB, ab, queueB, freshB, awaitB>>

\* GhostGrids.StopUnitNow at T, with IgcDeliveryService.UnitStopped.
Stop ==
    /\ phase = "a"
    /\ phase' = "stopped"
    /\ ready' = FALSE
    /\ UNCHANGED <<at, released, next, dir, toA, toB, ab, holdA, queueB, freshB, awaitB, got>>

\* GhostGrids.StartFromShadow on the end marker, with IgcDeliveryService.UnitArriving.
StartB ==
    /\ phase = "stopped"
    /\ phase' = "b"
    /\ awaitB' = Gate
    /\ UNCHANGED <<at, ready, released, next, dir, toA, toB, ab, holdA, queueB, freshB, got>>

\* GhostGrids.Resume from the stopped copy: the Registry gave the flip back.
GiveBack ==
    /\ phase = "stopped"
    /\ phase' = "back"
    /\ released' = TRUE
    /\ UNCHANGED <<at, ready, next, dir, toA, toB, ab, holdA, queueB, freshB, awaitB, got>>

\* MyProgrammableBlock.CreateInstance on the node that simulates the unit again.
Instantiate ==
    /\ phase \in {"b", "back"}
    /\ ~ready
    /\ ready' = TRUE
    /\ UNCHANGED <<at, phase, released, next, dir, toA, toB, ab, holdA, queueB, freshB, awaitB, got>>

\* GhostGrids.TickFlips once the end marker's answer says "started": UnitReleased sends on what A held, then its
\* word that this was all.
Release ==
    /\ phase = "b"
    /\ ~released
    /\ LateArrival \/ toA = <<>>
    /\ released' = TRUE
    /\ ab' = ab \o holdA \o <<0>>
    /\ holdA' = <<>>
    /\ UNCHANGED <<at, phase, ready, next, dir, toA, toB, queueB, freshB, awaitB, got>>

\* PumpHolds on A: what still arrives for the unit follows it.
PumpA ==
    /\ phase = "b"
    /\ released
    /\ holdA # <<>>
    /\ ab' = ab \o holdA
    /\ holdA' = <<>>
    /\ UNCHANGED <<at, phase, ready, released, next, dir, toA, toB, queueB, freshB, awaitB, got>>

\* PumpHolds on A after the give-back: the held messages go to the block here.
PumpBack ==
    /\ phase = "back"
    /\ ready
    /\ holdA # <<>>
    /\ got' = got \o holdA
    /\ holdA' = <<>>
    /\ UNCHANGED <<at, phase, ready, released, next, dir, toA, toB, ab, queueB, freshB, awaitB>>

\* Route on B for what A sent on: A's word, or one of its messages, which goes ahead of the new ones.
RecvAB ==
    /\ ab # <<>>
    /\ ab' = Tail(ab)
    /\ CASE Head(ab) = 0 ->
                awaitB' = FALSE /\ UNCHANGED <<got, queueB>>
         [] Head(ab) # 0 /\ ready /\ queueB = <<>> ->
                got' = Append(got, Head(ab)) /\ UNCHANGED <<queueB, awaitB>>
         [] OTHER ->
                queueB' = Append(queueB, Head(ab)) /\ UNCHANGED <<got, awaitB>>
    /\ UNCHANGED <<at, phase, ready, released, next, dir, toA, toB, holdA, freshB>>

\* Route on B for a message sent to B itself.
RecvB ==
    /\ toB # <<>>
    /\ toB' = Tail(toB)
    /\ IF ready /\ ~Waits
       THEN got' = Append(got, Head(toB)) /\ UNCHANGED freshB
       ELSE freshB' = Append(freshB, Head(toB)) /\ UNCHANGED got
    /\ UNCHANGED <<at, phase, ready, released, next, dir, toA, ab, holdA, queueB, awaitB>>

\* PumpHolds on B: A's messages first, the new ones after A's word.
PumpB ==
    /\ phase = "b"
    /\ ready
    /\ \/ /\ queueB # <<>>
          /\ got' = got \o queueB
          /\ queueB' = <<>>
          /\ UNCHANGED freshB
       \/ /\ queueB = <<>>
          /\ ~awaitB
          /\ freshB # <<>>
          /\ got' = got \o freshB
          /\ freshB' = <<>>
          /\ UNCHANGED queueB
    /\ UNCHANGED <<at, phase, ready, released, next, dir, toA, toB, ab, holdA, awaitB>>

\* The endpoint directory of a third node names B. Without LateArrival only once nothing of the sender's is on
\* its way through A.
SwitchDir ==
    /\ at = "X"
    /\ phase = "b"
    /\ dir = "A"
    /\ LateArrival \/ (released /\ toA = <<>> /\ holdA = <<>> /\ ab = <<>>)
    /\ dir' = "B"
    /\ UNCHANGED <<at, phase, ready, released, next, toA, toB, ab, holdA, queueB, freshB, awaitB, got>>

Next ==
    \/ Send \/ RecvA \/ Stop \/ StartB \/ GiveBack \/ Instantiate \/ Release
    \/ PumpA \/ PumpBack \/ RecvAB \/ RecvB \/ PumpB \/ SwitchDir

Spec == Init /\ [][Next]_vars

\* The flip ends one way or the other, and the nodes keep taking and passing on what waits. Whether a flip
\* happens at all (Stop) and when a third node's directory changes (SwitchDir) carry no fairness.
FairSpec ==
    /\ Spec
    /\ WF_vars(Send) /\ WF_vars(RecvA) /\ WF_vars(RecvAB) /\ WF_vars(RecvB)
    /\ WF_vars(StartB \/ GiveBack) /\ WF_vars(Instantiate) /\ WF_vars(Release)
    /\ WF_vars(PumpA) /\ WF_vars(PumpBack) /\ WF_vars(PumpB)

Messages == 1..N
Mail == UNION {[1..n -> Messages \cup {0}] : n \in 0..(N + 1)}

TypeOK ==
    /\ at \in Senders
    /\ phase \in {"a", "stopped", "b", "back"}
    /\ ready \in BOOLEAN /\ released \in BOOLEAN /\ awaitB \in BOOLEAN
    /\ next \in 1..(N + 1)
    /\ dir \in {"A", "B"}
    /\ toA \in Mail /\ toB \in Mail /\ ab \in Mail
    /\ holdA \in Mail /\ queueB \in Mail /\ freshB \in Mail /\ got \in Mail

\* S1. The script receives no message twice.
Once == \A i, j \in 1..Len(got) : i # j => got[i] # got[j]

\* S2. The script receives the messages in the order they were sent.
InOrder == \A i, j \in 1..Len(got) : i < j => got[i] < got[j]

\* S3. A message is on its way, waits on a node, or was received: none is on a copy no node simulates.
NoLoss ==
    (next = N + 1 /\ toA = <<>> /\ toB = <<>> /\ ab = <<>>
        /\ holdA = <<>> /\ queueB = <<>> /\ freshB = <<>>) => Len(got) = N

\* L1. Every message reaches the script, whichever way the flip ends.
Delivered == <>(Len(got) = N)

=============================================================================
