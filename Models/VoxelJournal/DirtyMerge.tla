----------------------------- MODULE DirtyMerge -----------------------------
EXTENDS Integers

\* Two cells of one dirty range on node-1, both pristine rock (content 9).
\* node-1 cut cell L to 2 and has not published the range. node-2's write,
\* sequenced first, cut cell F to 1. It is an absolute range that also covers
\* L with the content node-2 held there: 9. FlushDirty captures node-1's range
\* just before that write lands and publishes it after it, so every replica
\* ends with the capture in both cells.
CONSTANT MergeCut
Cells == {"L", "F"}
Foreign == [c \in Cells |-> IF c = "F" THEN 1 ELSE 9]
Min(a, b) == IF a < b THEN a ELSE b
VARIABLES content, queued, applied, echoed
vars == <<content, queued, applied, echoed>>

Init ==
    /\ content = [c \in Cells |-> IF c = "L" THEN 2 ELSE 9]
    /\ queued = content /\ applied = FALSE /\ echoed = FALSE

\* VoxelJournalCoverage.KeepBothCuts: the lower content wins in the overlap.
Apply ==
    /\ ~applied /\ applied' = TRUE
    /\ queued' = IF MergeCut THEN [c \in Cells |-> Min(content[c], Foreign[c])] ELSE content
    /\ content' = Foreign
    /\ UNCHANGED echoed

Echo ==
    /\ applied /\ ~echoed /\ echoed' = TRUE /\ content' = queued
    /\ UNCHANGED <<queued, applied>>

Spec == Init /\ [][Apply \/ Echo]_vars
CutRetained == echoed => content["L"] = 2
ForeignRetained == echoed => content["F"] = 1
=============================================================================
