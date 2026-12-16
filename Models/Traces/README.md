# Trace validation

A model can pass every check while the code does something else. The tools here close that gap for
the [Handover](../Handover/README.md) model in both directions:

- `logs2trace.py` and `validate.py` take the logs of recorded cluster runs and ask TLC whether each
  handover in them is a behavior of the model.
- `cex2scenario.py` takes a counterexample TLC found in the model and writes the skeleton of a rig
  scenario that replays it.

Nothing here starts a cluster. The inputs are logs that already exist.

## Running

```
Models/Traces/check-run.sh RESULTS_DIR_OR_LOG... [--out DIR]
```

An argument is a folder (every folder below it with a `gateway.log` is one run, as the rigs write
them) or a single `gateway.log` or `host.log` of the live cluster. The output is one `PASS` or
`FAIL` line per run and a summary; the exit code is 1 when a handover does not follow the model.
Java 17 is needed, as for `Models/check.sh`.

```
Test/run_suite.py --validate-traces ...
```

runs the same check over the suite's result folder when the scenarios are done and prints it after
the suite's own summary. It is off by default and does not change the suite's exit code: a failed
trace can mean the model is wrong.

`Models/Traces/test.sh` checks the tooling itself against the three small logs in `samples/`.

`check-run.sh` is the two steps below in one call. Run them separately to keep the traces:

```
Models/Traces/logs2trace.py OUT RESULTS_DIR_OR_LOG...   # OUT/episodes.jsonl, OUT/shapes/*.json
Models/Traces/validate.py OUT [--per-run]               # OUT/results.json, TLC logs in OUT/tlc
```

`MODELS_HEAP` (default 1g), `MODELS_STATE_DIR` and `MODELS_TLC_LOCK` (a lock file, so that only one
TLC runs at a time on a shared machine) are read by `validate.py`. `MODELS_JOBS` is the number of
shapes checked at the same time, each by its own one-worker TLC of about 1 GB. `MODELS_MAX_FAILURES`
(default 2) is the largest failure budget tried.

For many traces, split the shapes over several machines. Copy `Models` and `OUT` to each, run one
shard on each, copy the `results.I-N.json` files back into `OUT` and merge them:

```
MODELS_JOBS=10 Models/Traces/validate.py OUT --shard 1/3    # on the first of three machines
Models/Traces/validate.py OUT --merge [--per-run]           # the summary over all shards
```

## Events

The logs already carry one line per step of the handover; no log line was added for this.

Gateway (`gateway.log`, or the `[gateway ...]` lines of `host.log`):
`handover transferId=<id> partition=<p> state=<state>`, written by `DirectGateway.LogTransfer`.

| `state=` | Step of the model | In the trace specification |
| --- | --- | --- |
| `begun` | `GwBegin` | the step itself |
| `captured`, `prepared`, `imported` | the capture, prepare or import call was answered | a condition on the state; the sends `GwCaptured` and `GwPrepared` are not logged |
| `active`, `committed` | `GwImported` (`Activate`), `GwCommit` | the steps |
| `target-committed`, `released` | `GwTargetCommitted`, `GwReleased` | the steps |
| `discarded`, `discard-not-found` | `GwDiscardAcked` | the step; `discarded` also needs the target's record discarded |
| `source-thawed`, `source-thaw-not-found` | the thaw was answered | a condition; the source's record is thawed, or is not |
| `aborted` | `GwThawAcked` with `registry.Abort` | the step, and the record ends Aborted |
| `source-held` | `GwDiscardFailed` that leaves the source frozen (PR 263) | the step |
| `restart-abort`, `restart-complete`, `restart-recover` | `RcDone` | the step, with reconciliation's decision |

and `lease expired partition=<p> node=<n> epoch=<e> generation=<g>` (`GatewayRegistry.ExpireLeases`)
is `Expire`.

Nodes (`node-N.log` next to the `gateway.log`): `handover_phase transferId=<id> partition=<p>
phase=<phase>`, written by `HandoverPhaseTimer`. `capture`, `prepare_import`, `import_finish`
(`import` in older builds), `commit`, `release`, `discard` and `thaw` are the handlers `OnCapture`
to `OnRelease`. A line with `error=` changed nothing and is skipped. `recovery claimed partition <p>`
while a handover of that partition is open is `Recover`.

What the logs do not carry:

- The generation and the node epochs of a handover. The handover lines have the transfer id and the
  partition only. The trace specification leaves them to TLC, which is enough to check the order of
  the steps but not that the code used the generation the model expects. Adding `generation=`,
  `source=<node>:<epoch>` and `target=<node>:<epoch>` to the `begun` line and `committedGeneration=`
  to `committed` would close this. It was not done here: no action of the model is unrecoverable
  without it.
- Which node a line of the live cluster's `host.log` came from. Node lines there have no node
  prefix, so live traces use the Gateway's events only.
- Requests sent, timeouts, reconciliation's probes and decisions before the last one, a lease that
  lapses before it expires, crashes and restarts. These are the steps the trace specification lets
  TLC insert between two logged events.
- The Registry's own record of the handover. The rigs do not keep the Registry's state file, and it
  holds the newest state of each record, not its history.

States outside the model are dropped by the converter and counted in its output: client switching
(`sessions-attached`, `adopt-ready`, `adopted`, `target-traffic-ready`, `unfrozen`,
`source-restored`, `source-readopted`), the durable tee (`tee-*`), the capture pause. `prepared` with `with=import` is dropped too: builds
that send the prepare together with the import log it before the call, so it says nothing about the
target. A handover with that line is checked with the model's `MergedCalls` switch on, and the
target's `prepare_import` phase, a part of its import there, is not an event.

## How a trace is checked

An episode is the run of handovers of one partition from a `begun` to the point where every
transfer begun so far is settled (`released`, `aborted` or `restart-*`). Each episode starts from
the model's initial state. Episodes with the same events in the same order are one shape, with the
transfers numbered and the nodes renamed in order of appearance, and each shape is checked once
(78 shapes for the 6,723 handovers of the rig results).

`Handover/HandoverTrace.tla` extends the model with a cursor into the Gateway's events and one into
each node's events. A step is a step of the model that is the next event of one of the logs, or one
of the unlogged steps. Two logs are ordered against each other only where their timestamps are more
than 5 s apart (`CLOCK_MARGIN` in `logs2trace.py`): the Gateway's lines have whole seconds and a
region host's clock can be off. Within that margin TLC is free to interleave them. A node log in
another time zone than the Gateway's (UTC on a region host) is shifted by whole quarter hours first. A node whose log
is there has to show every change of its transfer records. A node log that starts in the
middle of a handover (the rigs keep the tail of long logs) is left out for that handover.

TLC searches for a behavior that consumes every event. `validate.py` tries, in this order:

1. the model with a failure budget of 0, then 1, then 2 node crashes, Gateway crashes and timeouts.
   The fixes of SE-2235, SE-2362 and SE-2328 have no switch any more, so a build from before them
   whose run shows a late import after the thaw, a thaw of a source the Registry moved past, or a
   capture after the abort comes out UNSAFE or REJECTED;
2. the same with `ZombieLapse`: a running node may lose its lease. This is outside the Handover
   model, which takes a node whose lease lapsed as stopped. A cut region link does exactly that,
   and the multi-region rig runs are full of them.

The first combination that explains the trace is recorded. Then the search is repeated with the
model's safety properties S1 to S5 as a constraint. The verdicts:

| Verdict | Meaning |
| --- | --- |
| accepted | Some behavior of the model produces these events and stays inside S1 to S5 |
| UNSAFE | The model can produce the events, but every such behavior passes through a state that breaks a safety property. The run did something the properties forbid |
| REJECTED | No behavior of the model produces these events within the budgets. The output names the first event each log could not place |

For UNSAFE and REJECTED, decide whether the model or the code is wrong, as for any violation
(`Models/README.md`, "A violation"). `accepted.log` or `tlc.log` in the shape's folder under the
state directory has TLC's output; `Models/trace.py` condenses the behavior in it.

Limits of this check:

- It is existential. "Accepted" means the log is consistent with the model, not that the code took
  the path TLC found.
- Each episode starts from the initial state, so what an earlier, settled handover left behind on a
  node is not carried over.
- A Gateway restart is not read from the log; TLC may insert one when the budget allows it.
- A rejection costs the whole ladder. With node logs that is seconds. A trace of Gateway events
  only that the model rejects takes hours at a failure budget of 2, which is why `test.sh` runs
  with `MODELS_MAX_FAILURES=0`.

## From a counterexample to a rig scenario

```
Models/Traces/cex2scenario.py TLC_LOG [SCENARIO_ID] > Test/scenarios_<name>.py
```

reads the counterexample in a TLC log of the Handover model and prints a scenario function with the
steps in order. Steps the cluster takes by itself become waits for their log line. Failures become
the injections the rig has:

| Step of the model | In the scenario |
| --- | --- |
| `NodeCrash`, `NodeRestart` | `bench.cluster.kill(slot=...)`, start the slot again |
| `GatewayCrash` | SIGKILL and restart of the Gateway, as in `scenarios_recovery.py` |
| `GwFail`, `GwDiscardFailed`, `GwThawFailed` (a call that times out) | the addressed node is stopped with SIGSTOP before the call is sent and continued where the model handles the late request, as `scenarios_recovery.py` does |
| a request handled after a Gateway crash | the same stop and continue |
| `LeaseLapse`, `Expire`, `Reconcile`, `Recover`, `FencedPurge` | a wait for the log line |

The last line is the violated property as the scenario's check. The output is a skeleton: the
helper names (`start_handover`, `stop_process`, `continue_process`, `restart_gateway`, `wait_for`,
`check`) are to be bound to the helpers of the scenario file it goes into, and a model step that
loses an answer becomes a late request, which is what a rig can do.

## Samples

The validator uses the current handover rules for all three recorded examples.
`test.sh` sets the failure budget to zero. A node log with a successful capture
and no intervening crash must still have the transfer when cleanup arrives.

| Folder | Source | Current verdict |
| --- | --- | --- |
| `drift` | P3-HND-DRIFT | Reject the first abort at `source-thaw-not-found` after a logged capture. Accept the second abort. |
| `rejected` | Handwritten sequence | Reject `released` before `committed`. |
| `late-thaw` | P2-REGION-DEAD-HANDOVER, 2026-12-04 | Accept the first move. Reject the second at `restart-recover` with a pending source thaw. |

A thaw for an unknown transfer leaves a tombstone that refuses a later capture.
After another node recovers the partition, cleanup must release the stale copy.
The older model could follow the stale thaw through an unsafe state. The current
model rules it out. The results below describe the older model.

The test also checks two temporary copies. It changes only the first abort's
gateway result to `source-thawed` in one copy and the stale node's `thaw` to
`release` in the other. All four handovers in those copies must pass safely.

## Results

Checked on 2026-12-06 on Linux with TLC 2.19, against the model of this branch (it follows cluster
`main` at 4d84a7d and has the `MergedCalls` switch).

| Input | Handovers | Accepted | UNSAFE | REJECTED |
| --- | --- | --- | --- | --- |
| Rig results in `~/cluster-test-results`: 902 runs, 477 of them with handovers, 78 shapes | 6,723 | 6,703 | 9 | 11 |
| Live cluster logs: one `gateway.log` (2026-11-14, 11.7 hours) and four `host.log` files (2026-11-06 to 2026-11-14), 4 shapes | 3,904 | 3,904 | 0 | 0 |

Of the rig handovers 6,669 are explained by the model as on `main` without any failure, 25 need the
PR 263 switch (their runs log `source-held`), and 9 need one failure. Every live handover is
explained by `main` without a failure. The live logs are Gateway events only, and two of the host
logs cover the same morning, so some of their handovers are counted twice. No log of a full live
day is on this machine.

The rig shapes were checked as three shards on three machines, 8 to 12 at a time, in about 3
minutes. The first validation, on 2026-12-05 against the model before `MergedCalls`, rejected 17
handovers of `P2-REGION-LINK-LOSS` because the builds of the multi-region runs send the prepare and
the import as one call. With the switch the model follows 6 of them, and the other 11 stop one step
later.

The 9 UNSAFE handovers are two faults of the code, both filed:

- 3 are [SE-2362](https://tasks.cometworks.se/tasks/SE-2362): the source's lease expires during the
  handover, another node recovers the partition, and the cleanup then thaws the frozen source, so
  two nodes simulate the partition until the source's fenced exit (S1). The runs are
  `se2199acc/mr-hosts-on-wg1420-20261204-155442Z/P2-REGION-DEAD-HANDOVER`, the same scenario in
  `...-195741Z`, and `se2199notice/20261204-163558Z/P2-FREEZE-TEE-WAIT`.
- 6 are [SE-2235](https://tasks.cometworks.se/tasks/SE-2235), the late import that PR 263 fences:
  `P2-REGION-LINK-LOSS` in six runs of 2026-12-04 started before 11:00 UTC, whose builds were from
  before the fix. The region link is cut after the capture, the Gateway gives up on the combined
  call and thaws the source, and the target imports the body about 30 s later (S5). The Gateway
  then has the target discard the copy.

The 11 REJECTED handovers are a gap of the model: `P2-REGION-LINK-LOSS` in the runs of 2026-12-04
from 13:22 UTC on, with the fix of PR 263. The Gateway gives up on the combined call, cannot reach
the target for the discard, and logs `source-held` 20 s after `begun`: the Registry refuses to
fence the target because the target has claimed its grant. The target's import is logged 9 s after
that, when the link is back, and then its discard and the source's thaw. In the model the target
claims the grant and imports in one step (`HImport`), so `source-held` cannot come before the
import. The code did the safe thing here: the source stayed frozen until the target had discarded.
The model needs the claim as a step of its own to follow these runs.
