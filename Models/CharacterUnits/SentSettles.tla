---------------------------- MODULE SentSettles ----------------------------
EXTENDS Naturals
CONSTANTS Retry,       \* the source asks again for a body it still marks as sent
          DeathTakes,  \* a death on the target takes a row that still names the source
          FenceSent,   \* the target's report since the send beats the source's transit report
          SilentRow    \* a row in transit that nobody reports lets go

\* One flip that committed: the unit runs on the target. The follow that brings its standing body
\* may fail at any step before the body is there. A hit on the sent body is deferred: it dies on
\* the target.
VARIABLES
    marked,  \* the source's Sent entry: its copy stands still and takes no damage
    hit,     \* a deferred death on the source
    target,  \* the body on the target: "none", "alive", "dead"
    row,     \* the Registry's row: "source" (living there), "transit", "target", "dead"
    follow   \* a follow is under way
vars == <<marked, hit, target, row, follow>>

Init == /\ marked = TRUE /\ hit = FALSE /\ target = "none"
        /\ row \in {"source", "transit"} /\ follow = TRUE

\* A hit after the release of a body that arrived is ignored (DefersDeath, DeathLate) and not modeled.
Hit == /\ marked /\ ~hit /\ hit' = TRUE /\ UNCHANGED <<marked, target, row, follow>>
\* The target already has the body when a retry settles a copy: only the death goes there.
Arrive == /\ follow /\ marked
          /\ target' = IF hit \/ target = "dead" THEN "dead" ELSE "alive"
          /\ UNCHANGED <<marked, hit, row, follow>>
Drop == /\ follow /\ marked /\ target # "none" /\ (hit => target = "dead")
        /\ marked' = FALSE /\ follow' = FALSE /\ UNCHANGED <<hit, target, row>>
Fail == /\ follow /\ follow' = FALSE /\ UNCHANGED <<marked, hit, target, row>>
AskAgain == /\ Retry /\ marked /\ ~follow /\ follow' = TRUE
            /\ UNCHANGED <<marked, hit, target, row>>
Dies == /\ target = "alive" /\ target' = "dead" /\ UNCHANGED <<marked, hit, row, follow>>

SourceReports == /\ marked /\ row # "dead"
                 /\ ~(FenceSent /\ row = "target")
                 /\ row' = "transit" /\ UNCHANGED <<marked, hit, target, follow>>
TargetReports == /\ target \in {"alive", "dead"}
                 /\ row' = IF target = "alive" THEN "target"
                           ELSE IF DeathTakes \/ row \in {"target", "dead"} THEN "dead"
                           ELSE row
                 /\ UNCHANGED <<marked, hit, target, follow>>
\* The target lost the body before it reported it (its save, a close), and the source dropped it.
Lost == /\ ~marked /\ target \in {"alive", "dead"} /\ row = "transit"
        /\ target' = "lost" /\ UNCHANGED <<marked, hit, row, follow>>
LetGo == /\ SilentRow /\ row = "transit" /\ ~marked /\ target = "lost"
         /\ row' = "dead" /\ UNCHANGED <<marked, hit, target, follow>>

Next == Hit \/ Arrive \/ Drop \/ Fail \/ AskAgain \/ Dies \/ SourceReports \/ TargetReports \/ Lost \/ LetGo
\* A follow that keeps failing for good settles nothing: strong fairness of its steps.
Spec == Init /\ [][Next]_vars /\ WF_vars(AskAgain) /\ SF_vars(Arrive) /\ SF_vars(Drop)
             /\ WF_vars(TargetReports) /\ WF_vars(LetGo)

\* The source's copy does not stand frozen for good, and joins find a route.
SourceLetsGo == <>[](~marked)
RouteSettles == <>[](row \in {"target", "dead"})
\* A deferred death is never lost.
DeathKept == [](hit /\ ~marked => target # "alive")
\* The row never goes back into transit once the target reported.
NoAlternation == [][row = "target" => row' # "transit"]_vars
=============================================================================
