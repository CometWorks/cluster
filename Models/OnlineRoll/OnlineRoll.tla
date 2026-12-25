------------------------------ MODULE OnlineRoll ------------------------------
(***************************************************************************)
(* The online roll of a managed deployment (SE-2095) with its rollback and *)
(* confirm (SE-2097, PR 326): the regular slots move to a candidate one at *)
(* a time, the World Authority moves by a swap onto the warm standby       *)
(* (SE-2096), and the Registry admits a node only on an admitted revision. *)
(* Revisions are "old" (the deployment's at the start) and "new" (the      *)
(* candidate). README.md maps every variable and action to the code.       *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS
    Regs,               \* regular node slots (model values)
    Was,                \* World Authority slots (model values); the first one starts as the World Authority
    GwChange,           \* TRUE: the candidate changes the Gateway alone (SE-2104); no round runs
    RollbackChecksWa,   \* TRUE: PR 326, rollback is refused while the World Authority runs the candidate
    ConfirmChecksWa,    \* TRUE: PR 326, confirm needs the World Authority on the candidate
    GwOnlyAdmitsFrom,   \* TRUE: PR 326, after a Gateway-only confirm the old revision stays admitted
    SwapChecksPlan      \* TRUE: the code since SE-2502, a swap is refused onto a standby that does not run its slot's revision

Revs == {"old", "new"}
Cand == "new"

VARIABLES
    dep,        \* the deployment's revision (ManagedDeployment.Revision, registry state, flushed)
    roll,       \* the roll record (ManagedRoll): st, back, gwOnly, from
    grev,       \* GatewayRevision: "new" once a Gateway swap put the Gateway on the candidate
    plan,       \* regular slot -> the revision its plan names, "none" = the deployment's
    run,        \* regular slot -> the revision its process proved, "down" while it is replaced
    wplan,      \* World Authority slot -> the revision its plan names, "none" = the deployment's
    wrun,       \* World Authority slot -> the bundle its process runs
    wrole       \* World Authority slot -> "active", "standby" (parked), "exiting", "down"

vars == <<dep, roll, grev, plan, run, wplan, wrun, wrole>>

FirstWa == CHOOSE w \in Was : TRUE

Init ==
    /\ dep = "old"
    /\ roll = [st |-> "none", back |-> FALSE, gwOnly |-> FALSE, from |-> "none"]
    /\ grev = "none"
    /\ plan = [s \in Regs |-> "none"] /\ run = [s \in Regs |-> "old"]
    /\ wplan = [w \in Was |-> "none"] /\ wrun = [w \in Was |-> "old"]
    /\ wrole = [w \in Was |-> IF w = FirstWa THEN "active" ELSE "standby"]

Assigned(p) == IF p = "none" THEN dep ELSE p
Active == CHOOSE w \in Was : wrole[w] = "active"

\* ManagedRoll.RevisionAdmitted.
Admitted(r) ==
    \/ r = dep
    \/ roll.st \notin {"none", "RolledBack"} /\ r = Cand
    \/ GwOnlyAdmitsFrom /\ roll.st = "Confirmed" /\ roll.gwOnly /\ r = roll.from

\* PointStandbys: every World Authority slot but the World Authority's.
PointStandbys(r) == [w \in Was |-> IF wrole[w] = "active" THEN wplan[w] ELSE r]

Target == IF roll.back THEN dep ELSE Cand
OnTarget(s) == Assigned(plan[s]) = Target /\ run[s] \in {Target, "down"}

-----------------------------------------------------------------------------
(* The Gateway's roll *)

\* POST /admin/v1/roll: the candidate is recorded and the parked standby restarts on it.
RollStart ==
    /\ ~GwChange /\ roll.st = "none"
    /\ roll' = [roll EXCEPT !.st = "Rolling"]
    /\ wplan' = PointStandbys(Cand)
    /\ UNCHANGED <<dep, grev, plan, run, wrun, wrole>>

\* StartRollStep: a spare, or the oldest serving node recycled into a spare, is assigned the target
\* and its slot restarts from that bundle (drain and Host restart in one step).
RollStep(s) ==
    /\ roll.st = "Rolling" /\ ~OnTarget(s)
    /\ plan' = [plan EXCEPT ![s] = IF roll.back THEN "none" ELSE Cand]
    /\ run' = [run EXCEPT ![s] = "down"]
    /\ UNCHANGED <<dep, roll, grev, wplan, wrun, wrole>>

\* Every regular slot is on the target: Rolled, or RolledBack (every plan back to the deployment's).
\* The World Authority slots are not looked at.
RollEnd ==
    /\ \A s \in Regs : run[s] = Target
    /\ roll.st = "Rolling" /\ \A s \in Regs : OnTarget(s)
    /\ roll' = [roll EXCEPT !.st = IF roll.back THEN "RolledBack" ELSE "Rolled"]
    /\ plan' = IF roll.back THEN [s \in Regs |-> "none"] ELSE plan
    /\ wplan' = IF roll.back THEN [w \in Was |-> "none"] ELSE wplan
    /\ UNCHANGED <<dep, grev, run, wrun, wrole>>

\* A failed gate or roll/abort stops the round where it is; roll (or rollback) resumes it.
RollAbort ==
    /\ roll.st = "Rolling"
    /\ roll' = [roll EXCEPT !.st = "Aborted"]
    /\ UNCHANGED <<dep, grev, plan, run, wplan, wrun, wrole>>

RollResume ==
    /\ roll.st = "Aborted"
    /\ roll' = [roll EXCEPT !.st = "Rolling"]
    /\ UNCHANGED <<dep, grev, plan, run, wplan, wrun, wrole>>

\* ManagedRoll.RollBack: refused while the World Authority runs the candidate, and until the old
\* World Authority parks as the standby after the swap back. The standby goes back at once.
RollBack ==
    /\ roll.st \in {"Rolling", "Rolled", "Aborted"} /\ ~(roll.st = "Rolling" /\ roll.back)
    /\ RollbackChecksWa => wrun[Active] # Cand
    /\ \E w \in Was : wrole[w] = "standby"
    /\ roll' = [roll EXCEPT !.st = "Rolling", !.back = TRUE]
    /\ wplan' = PointStandbys("none")
    /\ UNCHANGED <<dep, grev, plan, run, wrun, wrole>>

\* ManagedRoll.ConfirmRoll: the candidate becomes the deployment's revision; every slot names it.
Confirm ==
    /\ \E w \in Was : wrole[w] = "standby" /\ wrun[w] = dep
    /\ ~GwChange /\ roll.st = "Rolled" /\ ~roll.back
    /\ \A s \in Regs : run[s] = Cand
    /\ ConfirmChecksWa => wrun[Active] = Cand
    /\ dep' = Cand
    /\ roll' = [roll EXCEPT !.st = "Confirmed", !.from = dep]
    /\ plan' = [s \in Regs |-> Cand] /\ wplan' = [w \in Was |-> Cand]
    /\ UNCHANGED <<grev, run, wrun, wrole>>

\* SE-2104: the Gateway is swapped onto a candidate that changes the Gateway alone.
GatewaySwapCand ==
    /\ GwChange /\ grev = "none" /\ roll.st = "none"
    /\ grev' = Cand
    /\ UNCHANGED <<dep, roll, plan, run, wplan, wrun, wrole>>

\* ConfirmGatewaySwap: no round; the nodes keep running the old revision.
ConfirmGateway ==
    /\ GwChange /\ grev = Cand /\ roll.st = "none"
    /\ dep' = Cand /\ grev' = "none"
    /\ roll' = [st |-> "Confirmed", back |-> FALSE, gwOnly |-> TRUE, from |-> dep]
    /\ plan' = [s \in Regs |-> Cand] /\ wplan' = [w \in Was |-> Cand]
    /\ UNCHANGED <<run, wrun, wrole>>

-----------------------------------------------------------------------------
(* Nodes, the World Authority and the Host *)

\* A regular node dies; Host restarts its slot from the bundle the plan names.
NodeCrash(s) ==
    /\ run[s] # "down"
    /\ run' = [run EXCEPT ![s] = "down"]
    /\ UNCHANGED <<dep, roll, grev, plan, wplan, wrun, wrole>>

NodeSpawn(s) ==
    /\ run[s] = "down"
    /\ run' = [run EXCEPT ![s] = Assigned(plan[s])]
    /\ UNCHANGED <<dep, roll, grev, plan, wplan, wrun, wrole>>

\* POST /admin/v1/wa/swap (SwapRefusal): onto a parked standby. Its promotion registers it, which
\* the Registry refuses on a revision it does not admit (the swap then fails and changes nothing).
WaSwap(b) ==
    /\ wrole[b] = "standby" /\ Admitted(wrun[b])
    /\ SwapChecksPlan => wrun[b] = Assigned(wplan[b])
    /\ wrole' = [w \in Was |-> CASE w = b -> "active"
                                 [] wrole[w] = "active" -> "exiting"
                                 [] OTHER -> wrole[w]]
    /\ UNCHANGED <<dep, roll, grev, plan, run, wplan, wrun>>

WaExit(w) ==
    /\ wrole[w] = "exiting"
    /\ wrole' = [wrole EXCEPT ![w] = "down"]
    /\ UNCHANGED <<dep, roll, grev, plan, run, wplan, wrun>>

\* Host (NodeActualizer, SE-2155): a parked standby whose plan names another bundle is restarted.
WaRestart(w) ==
    /\ wrole[w] = "standby" /\ wrun[w] # Assigned(wplan[w])
    /\ wrole' = [wrole EXCEPT ![w] = "down"]
    /\ UNCHANGED <<dep, roll, grev, plan, run, wplan, wrun>>

WaSpawn(w) ==
    /\ wrole[w] = "down"
    /\ wrole' = [wrole EXCEPT ![w] = "standby"]
    /\ wrun' = [wrun EXCEPT ![w] = Assigned(wplan[w])]
    /\ UNCHANGED <<dep, roll, grev, plan, run, wplan>>

Next ==
    \/ RollStart \/ RollEnd \/ RollAbort \/ RollResume \/ RollBack \/ Confirm
    \/ GatewaySwapCand \/ ConfirmGateway
    \/ \E s \in Regs : RollStep(s) \/ NodeCrash(s) \/ NodeSpawn(s)
    \/ \E w \in Was : WaSwap(w) \/ WaExit(w) \/ WaRestart(w) \/ WaSpawn(w)

Spec == Init /\ [][Next]_vars

-----------------------------------------------------------------------------
(* Properties *)

TypeOK ==
    /\ dep \in Revs /\ grev \in {"none", Cand}
    /\ roll \in [st : {"none", "Rolling", "Rolled", "Aborted", "RolledBack", "Confirmed"},
                 back : BOOLEAN, gwOnly : BOOLEAN, from : Revs \cup {"none"}]
    /\ plan \in [Regs -> Revs \cup {"none"}] /\ run \in [Regs -> Revs \cup {"down"}]
    /\ wplan \in [Was -> Revs \cup {"none"}] /\ wrun \in [Was -> Revs]
    /\ wrole \in [Was -> {"active", "standby", "exiting", "down"}]
    /\ Cardinality({w \in Was : wrole[w] = "active"}) = 1

\* R1. Every serving regular node runs an admitted revision: its next registration is not refused.
NodesAdmitted == \A s \in Regs : run[s] # "down" => Admitted(run[s])

\* R2. The World Authority runs an admitted revision.
WaAdmitted == Admitted(wrun[Active])

\* R3. A rolled back deployment plans nothing on the candidate (Quasar may drop it from the Hosts).
BackIsClean == roll.st = "RolledBack" =>
    /\ \A s \in Regs : Assigned(plan[s]) = dep
    /\ \A w \in Was : Assigned(wplan[w]) = dep
=============================================================================
