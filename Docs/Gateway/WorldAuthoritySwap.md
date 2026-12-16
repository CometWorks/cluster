# World Authority swap onto a warm standby (SE-2096)

An online roll-out (SE-2093) replaces the World Authority (WA) by a new process on the new build. A cold
restart costs a lease lapse plus a full start, and every global command fails meanwhile. A swap onto a
warm standby holds global commands during the freeze. A swap can still fail after promotion.

## The standby

A WA process started with `CLUSTER_WA_STANDBY=1` boots Magnetar, its plugins and the dedicated server,
then waits at the point where a WA registers, before its world load. It holds no lease and no
generation and is not a node. Every 250 ms it sends its join request to
`POST /registry/world-authority/standby`, which runs the same admission checks as a registration
(managed inventory, token, hashes, compatibility contract). A build the Gateway would refuse is
refused while it waits, not at the swap, and the process exits. One standby at a time: a second one
gets 503 and asks again until the first has registered. `GET /registry/world-authority/standby` shows
it. A standby that has not asked for 5 s is gone.

The standby is also the failover: when no World Authority is left (none registered yet, or its lease
lapsed), it is promoted at its next poll. Not while the World Authority drains (Closed, writing its
Final) and not while a swap runs, which promotes it itself once the Final is safe.

## The swap

`POST /admin/v1/world-authority/swap` (`{standby?, maxFreezeSeconds?}`, default 30 s, at most 40 s so a
node stalled by the freeze stays below the 45 s simulation-stall drain) refuses with
409 unless a standby waits, the WA serves, and every regular node holds its commands through a
freeze (`global-freeze` in its contract, [Compatibility.md](../Compatibility.md)).

`waSwapChecks=v1` advertises the voxel check and thaw accounting. A managed roll with a standby and
a planned swap both refuse a reported voxel journal tail beyond its catalogued base. The Registry
checks again under its lock when closing the serving slot. The next slot cannot recover those
edits from the Final global save. Use a stopped update if this happens. The check cannot detect
unreported edits, changes after close or a stale standby directory. It does not change crash recovery.

An admitted swap runs as an operation.

1. **Freeze.** The Gateway queues the regular nodes' `Command`, `Request` and `Resync` frames for the
   WA instead of forwarding them. The heartbeat says `GlobalFreeze`; a node then holds its pending
   commands (their timeout restarts at the thaw, and a generation change no longer fails them). A
   plugin owner lookup for the WA waits up to 3 s and then answers Unavailable, which the node
   retries after the thaw. Player bindings wait for the thaw as well.
2. **Settle**, 1 s: the commands already at the WA are answered, so their results go into its Final
   or the journal.
3. **Final.** The Gateway closes the WA. Its heartbeat says `WaSwap`, so after the Final global save
   it reports Empty but keeps its process and node link until the swap ends: a regular node whose
   game thread waits on a frozen command cannot serve its copy of the Final, so the promoted WA may
   fetch it from the old one. It then exits without the 90 s hold for draining peers that a cluster
   stop needs.
4. **Promote.** The standby registers as the WA under a new generation, loads the world, restores the
   Final and replays the journal after it, as any replacement WA does.
5. **Thaw**, once the new WA serves and at least 2 s after its registration, so every node has the new
   generation from its heartbeat. The queued frames go to the new WA, rewritten to its generation. For
   10 s a frame still sent under the old generation is carried over the same way. A node applies a
   new generation on its game thread, which may be the thread waiting for the answer, so it also takes
   an answer under the generation its last heartbeat announced.

The freeze lasts from step 1 to step 5. The operation's result lists the time of each phase in ms
since the freeze (`settledMs`, `finalMs`, `replicatedMs`, `registeredMs`, `servingMs`, `thawedMs`), the
Final's save id, the number of frames submitted to the link (`queued`) and the number rejected
(`rejected`, including queue overflow). `coalesced` counts identical snapshot retries and periodic
full reports represented by an earlier queued frame from the same origin and epoch. Commands,
chat and delta reports always retain their own queue entries. The Gateway paces batches to avoid overflowing the relay's reliable channel. If draining
takes more than four seconds it rejects the remaining backlog at the next batch boundary. Even one
rejection fails the swap. Submission alone cannot prove delivery. Past
`maxFreezeSeconds` the swap thaws and fails. Once the WA was closed there is no way back to it: the
cluster then recovers as after a WA crash.

A node's game thread that waits for a banking or identity command stalls for the freeze. That is the
short world freeze the swap costs, and the reason for the limit.

The players hear of it from the caller, before the swap: global chat goes through the World Authority,
so it cannot be sent during the freeze. On production that is the 5, 2 and 1 minute warnings and the
"happening now" message of SE-2112 (`count_down` in `scripts/deploy-octahedron/deploy.py`, wired to the
swap by the online deploy mode, SE-2097); a test cluster gets only the last one.

## The old World Authority

It exits when the swap ends, so the next standby is a new process on the old build in the slot it left.
That is the rollback (SE-2097): swap back to it, then roll the nodes back (`POST /admin/v1/roll/rollback`,
[ManagedDeployment.md](ManagedDeployment.md) "Roll"). Until the release is confirmed the old bundle stays
staged; `POST /admin/v1/roll/confirm` restarts the standby on the new build.

## Under Quasar (SE-2155)

A managed deployment gets the standby as a second World Authority slot
([ManagedDeployment.md](ManagedDeployment.md) "Standby World Authority"); Quasar stages it with
`standby-world-authority-preparation`. Both slots start as standbys and the first one is promoted. A roll
restarts the parked standby on the candidate, so the swap moves the World Authority onto the candidate, and
the old slot comes back as the standby on the deployment's revision. A stopping cluster answers the standby's
poll with `Stop`, so it ends with exit code 0 instead of a refusal.

## Test

`Test/mixed_bench.py MIX-WA-STANDBY` swaps a WA on the old build to a standby on the new build, then to
a standby on the old build again, while both nodes send journaled banking transfers and node-1 sends
plugin global commands and both nodes' game threads send a steady burst of banking commands. It checks that no command failed, some were held across the freeze, the new WA
holds every transfer exactly once, the old WA exited with 0 and the client never reconnected, and it
records each freeze. On polaris (2026-12-01) both freezes took about 11 s, most of it the promoted WA's
world load after its registration (`registeredMs` about 2.7 s, `servingMs` about 10.8 s).
