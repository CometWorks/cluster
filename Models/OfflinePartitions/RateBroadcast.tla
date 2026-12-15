-------------------------- MODULE RateBroadcast --------------------------
EXTENDS Naturals, Sequences
CONSTANTS Coalesce, Changes
VARIABLES revision, dirty, building, queue, replica
vars == <<revision, dirty, building, queue, replica>>

Init == /\ revision = 0 /\ dirty = FALSE /\ building = 0
        /\ queue = <<>> /\ replica = 0

\* A revision can be a measurement or an epoch clear. Each record replaces
\* the previous one. A whole queued record exceeds the low-water mark.
Change ==
    /\ revision < Changes
    /\ revision' = revision + 1
    /\ dirty' = Coalesce
    /\ queue' = IF Coalesce THEN queue ELSE Append(queue, revision')
    /\ UNCHANGED <<building, replica>>

Start ==
    /\ dirty /\ building = 0 /\ queue = <<>>
    /\ building' = revision /\ dirty' = FALSE
    /\ UNCHANGED <<revision, queue, replica>>

Send ==
    /\ building # 0
    /\ queue' = Append(queue, building)
    /\ building' = 0
    /\ UNCHANGED <<revision, dirty, replica>>

Retry ==
    /\ building # 0
    /\ building' = 0 /\ dirty' = TRUE
    /\ UNCHANGED <<revision, queue, replica>>

Drain ==
    /\ queue # <<>>
    /\ replica' = Head(queue) /\ queue' = Tail(queue)
    /\ UNCHANGED <<revision, dirty, building>>

Next == Change \/ Start \/ Send \/ Retry \/ Drain
Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ WF_vars(Start) /\ SF_vars(Send) /\ WF_vars(Drain)

TypeOK == /\ revision \in 0..Changes /\ dirty \in BOOLEAN
          /\ building \in 0..revision /\ replica \in 0..revision
          /\ queue \in Seq(1..revision)
Bounded == Len(queue) <= 1
\* A change that has not reached capture, the queue or the replica stays visible.
PendingVisible ==
    (revision > replica /\ revision > building /\ revision \notin {queue[i] : i \in DOMAIN queue})
        => dirty
Converges == <>[](replica = revision)
=============================================================================
