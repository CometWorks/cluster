----------------------------- MODULE DirtyCapture -----------------------------
EXTENDS Integers

\* A foreign write (content 1) already has an earlier sequence than our
\* local cut (content 2). A later local edit (content 3) can arrive while
\* the echo of that cut is in flight.
CONSTANT CaptureBeforeApply, RememberReapply
VARIABLES content, dirty, firstRead, queued, applied, echoed, latest, overwritten
vars == <<content, dirty, firstRead, queued, applied, echoed, latest, overwritten>>

\* A large forced snapshot may already have published the same local cut.
Init ==
    /\ content = 2 /\ dirty = TRUE /\ firstRead = 0 /\ queued \in {0, 2}
    /\ applied = FALSE /\ echoed = 0 /\ latest = 2 /\ overwritten = FALSE

Read ==
    /\ dirty /\ firstRead' = content
    /\ dirty' = (firstRead # content)
    /\ queued' = IF firstRead = content THEN content ELSE queued
    /\ UNCHANGED <<content, applied, echoed, latest, overwritten>>

Apply ==
    /\ ~applied /\ applied' = TRUE /\ content' = 1
    /\ dirty' = (dirty /\ ~CaptureBeforeApply)
    /\ queued' = IF dirty /\ CaptureBeforeApply THEN content ELSE queued
    /\ UNCHANGED <<firstRead, echoed, latest, overwritten>>

EditAgain ==
    /\ applied /\ ~dirty /\ echoed = 0 /\ latest = 2 /\ queued = 2
    /\ latest' = 3 /\ content' = 3 /\ dirty' = TRUE /\ firstRead' = 0
    /\ UNCHANGED <<queued, applied, echoed, overwritten>>

Echo ==
    /\ applied /\ queued # 0 /\ echoed = 0 /\ echoed' = 2
    /\ content' = IF latest = 3 THEN 2 ELSE queued
    /\ overwritten' = RememberReapply
    /\ dirty' = (dirty /\ ~CaptureBeforeApply)
    /\ queued' = IF dirty /\ CaptureBeforeApply THEN content ELSE queued
    /\ UNCHANGED <<firstRead, applied, latest>>

EchoAgain ==
    /\ echoed = 2 /\ latest = 3 /\ ~dirty /\ echoed' = 3
    /\ content' = IF overwritten THEN queued ELSE content
    /\ UNCHANGED <<dirty, firstRead, queued, applied, latest, overwritten>>

Spec == Init /\ [][Read \/ Apply \/ EditAgain \/ Echo \/ EchoAgain]_vars
CutRetained == echoed = latest => content = latest
===============================================================================
