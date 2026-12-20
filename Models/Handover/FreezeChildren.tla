--------------------------- MODULE FreezeChildren ---------------------------
EXTENDS Naturals, FiniteSets
CONSTANT ByReference
\* Two subparts share ID 0 under a registered root. Distinct initial
\* velocities make an overwrite visible even if insertion no longer throws.
Children == {1, 2}
Key(c) == IF ByReference THEN c ELSE 0
VARIABLES phase, deferred, frozen, velocity
vars == <<phase, deferred, frozen, velocity>>
Init == /\ phase = "created"
        /\ deferred = [i \in {} |-> 0]
        /\ frozen = {}
        /\ velocity = [c \in Children |-> c]
Defer == /\ phase = "created"
         /\ phase' = "added"
         /\ deferred' = [k \in {Key(c) : c \in Children} |->
               velocity[CHOOSE c \in Children : Key(c) = k]]
         /\ velocity' = [c \in Children |-> 0]
         /\ UNCHANGED frozen
Freeze(c) == /\ phase = "added"
             /\ Key(c) \notin frozen
             /\ frozen' = frozen \cup {Key(c)}
             /\ UNCHANGED <<phase, deferred, velocity>>
Thaw == /\ phase = "added"
        /\ Cardinality(frozen) = Cardinality(Children)
        /\ phase' = "thawed"
        /\ velocity' = [c \in Children |-> deferred[Key(c)]]
        /\ frozen' = {}
        /\ UNCHANGED deferred
Next == Defer \/ (\E c \in Children : Freeze(c)) \/ Thaw
Spec == Init /\ [][Next]_vars
CanFinish == phase = "thawed" \/ ENABLED Next
Restored == phase = "thawed" => (frozen = {} /\ velocity = [c \in Children |-> c])
=============================================================================
