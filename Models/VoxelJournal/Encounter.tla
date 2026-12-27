------------------------- MODULE Encounter -------------------------
EXTENDS Naturals
CONSTANT Nodes
VARIABLES disk, replica, build, rock, mined, grid
vars == <<disk, replica, build, rock, mined, grid>>
Init == /\ disk = 0 /\ replica = [n \in Nodes |-> 0]
        /\ build = [n \in Nodes |-> 0] /\ rock = build
        /\ mined = FALSE /\ grid = FALSE
Commit == /\ disk = 0 /\ disk' = 1
          /\ UNCHANGED <<replica, build, rock, mined, grid>>
Receive(n) == /\ replica' = [replica EXCEPT ![n] = disk]
              /\ UNCHANGED <<disk, build, rock, mined, grid>>
Start(n) == /\ replica[n] = 1 /\ rock[n] = 0 /\ build[n] = 0
            /\ build' = [build EXCEPT ![n] = IF mined THEN 2 ELSE 1]
            /\ UNCHANGED <<disk, replica, rock, mined, grid>>
Finish(n) == /\ build[n] # 0
             /\ build' = [build EXCEPT ![n] = 0]
             /\ rock' = [rock EXCEPT ![n] =
                  IF replica[n] = 1 /\ (~mined \/ build[n] = 2) THEN build[n] ELSE 0]
             /\ UNCHANGED <<disk, replica, mined, grid>>
Spawn(n) == /\ disk = 1 /\ replica[n] = 1 /\ rock[n] # 0
            /\ grid' = TRUE /\ UNCHANGED <<disk, replica, build, rock, mined>>
Mine == /\ grid /\ mined' = TRUE
        /\ rock' = [n \in Nodes |-> IF rock[n] # 0 THEN 2 ELSE 0]
        /\ UNCHANGED <<disk, replica, build, grid>>
Cleanup == /\ grid /\ disk' = 2 /\ grid' = FALSE
           /\ UNCHANGED <<rock, replica, build, mined>>
Drop(n) == /\ replica[n] = 2 /\ rock' = [rock EXCEPT ![n] = 0]
           /\ UNCHANGED <<disk, replica, build, mined, grid>>
Restart(n) == /\ replica' = [replica EXCEPT ![n] = 0]
              /\ build' = [build EXCEPT ![n] = 0] /\ rock' = [rock EXCEPT ![n] = 0]
              /\ UNCHANGED <<disk, mined, grid>>
Next == Commit \/ Cleanup \/ Mine \/ \E n \in Nodes :
        Receive(n) \/ Start(n) \/ Finish(n) \/ Spawn(n) \/ Drop(n) \/ Restart(n)
Durable == grid => disk = 1
NoRollback == mined => \A n \in Nodes : rock[n] # 1
NoResurrection == [][\A n \in Nodes : (replica[n] = 2 /\ rock[n] = 0) => rock'[n] = 0]_vars
====================================================================
