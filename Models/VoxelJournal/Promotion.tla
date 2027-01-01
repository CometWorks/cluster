----------------------------- MODULE Promotion -----------------------------
\* SE-3067: two World Authority slots, each with its own voxel journal and mod Storage on disk (VoxelJournal.tla has
\* one authority with one journal). A swap, a crash or a cold start can hand the role to either slot. The Registry
\* keeps the data slot: the slot whose disk holds the current data. A slot that registers without being the data slot
\* copies that slot's data before it loads its journal, and only then becomes the data slot.
EXTENDS Naturals

CONSTANTS
    Slots,          \* the World Authority slots
    MaxEntries,     \* bound: journal entries the cluster writes
    MaxCrashes,     \* bound: crashes of the serving process
    Adopt,          \* TRUE: a promoted slot copies the data slot's data (FALSE: cluster 0.4.44)
    Seal,           \* TRUE: a closing World Authority refuses entries from before it reports Empty
    ConfirmLast     \* TRUE: the data slot moves after the copy (FALSE: with the registration)

VARIABLES
    disk,           \* slot -> entries in its journal on disk
    acked,          \* entries a World Authority acknowledged; their writer deletes them from its outbox
    data,           \* the data slot in the Registry's state
    authority,      \* the registered World Authority slot, or None
    phase,          \* "Down", "Starting", "Copied", "Serving", "Closed" (Empty reported, process still up)
    closed,         \* the slot a swap closed, whose process still answers, or None
    crashes

vars == <<disk, acked, data, authority, phase, closed, crashes>>
None == "none"
Next1 == CHOOSE n \in 1..(MaxEntries + 1) : n \notin acked /\ \A m \in 1..(n - 1) : m \in acked

Init ==
    /\ disk = [s \in Slots |-> {}]
    /\ acked = {}
    /\ data = None
    /\ authority = None
    /\ phase = "Down"
    /\ closed = None
    /\ crashes = 0

Register(s) ==
    /\ phase \in {"Down", "Closed"}
    /\ s # closed
    /\ authority' = s
    /\ IF data \in {None, s} \/ ~Adopt
         THEN phase' = "Copied"
         ELSE phase' = "Starting"
    /\ data' = IF data = None \/ ~ConfirmLast THEN s ELSE data
    /\ UNCHANGED <<disk, acked, closed, crashes>>

\* The copy replaces the slot's old journal as a whole (staging folder, rename).
Copy ==
    /\ phase = "Starting"
    /\ disk' = [disk EXCEPT ![authority] = disk[data]]
    /\ phase' = "Copied"
    /\ UNCHANGED <<acked, data, authority, closed, crashes>>

\* The slot confirms its data to the Registry, which stores it, and then loads its journal and the world.
Serve ==
    /\ phase = "Copied"
    /\ data' = authority
    /\ phase' = "Serving"
    /\ UNCHANGED <<disk, acked, authority, closed, crashes>>

Accept ==
    /\ phase = "Serving"
    /\ Next1 <= MaxEntries
    /\ disk' = [disk EXCEPT ![authority] = @ \cup {Next1}]
    /\ acked' = acked \cup {Next1}
    /\ UNCHANGED <<data, authority, phase, closed, crashes>>

\* A request that reaches the closed World Authority: it still answers while the swap runs.
LateAccept ==
    /\ ~Seal
    /\ closed # None
    /\ Next1 <= MaxEntries
    /\ disk' = [disk EXCEPT ![closed] = @ \cup {Next1}]
    /\ acked' = acked \cup {Next1}
    /\ UNCHANGED <<data, authority, phase, closed, crashes>>

Close ==
    /\ phase = "Serving"
    /\ closed = None
    /\ phase' = "Closed"
    /\ closed' = authority
    /\ authority' = None
    /\ UNCHANGED <<disk, acked, data, crashes>>

\* The closed process exits when the swap ends.
Exit ==
    /\ closed # None
    /\ phase \in {"Serving", "Down"}
    /\ closed' = None
    /\ UNCHANGED <<disk, acked, data, authority, phase, crashes>>

Crash ==
    /\ crashes < MaxCrashes
    /\ phase \in {"Starting", "Copied", "Serving"}
    /\ crashes' = crashes + 1
    /\ authority' = None
    /\ phase' = "Down"
    /\ UNCHANGED <<disk, acked, data, closed>>

Next == (\E s \in Slots : Register(s)) \/ Copy \/ Serve \/ Accept \/ LateAccept \/ Close \/ Exit \/ Crash
Spec == Init /\ [][Next]_vars

\* No acknowledged entry is missing from the journal of the World Authority that serves.
AckedServed == phase = "Serving" => acked \subseteq disk[authority]
\* The data slot always has every acknowledged entry, so a crash at any point loses none.
AckedKept == data # None => acked \subseteq disk[data]
=============================================================================
