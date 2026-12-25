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
Final) and not while a swap runs, which promotes it itself once the Final is safe. With two managed World
Authority slots, a standby in the slot without the newest generation waits up to 120 s for the other slot
first, and that slot takes its place when it asks, except during a swap (SE-2661,
[ManagedDeployment.md](ManagedDeployment.md) "Standby World Authority").

## The swap

`POST /admin/v1/world-authority/swap` (`{standby?, maxFreezeSeconds?}`, default and maximum 120 s)
returns 409 unless a standby waits, the WA serves, the standby can take over the WA's data (below), and every regular node holds its commands through a
freeze (`global-freeze` in its contract, [Compatibility.md](../Compatibility.md)). Then it runs as an
operation:

1. **Pause simulation** using the [maintenance protocol](Maintenance.md), then **freeze commands**. The Gateway queues the regular nodes' `Command`, `Request` and `Resync` frames for the
   WA instead of forwarding them. The heartbeat says `GlobalFreeze`; a node then holds its pending
   commands (their timeout restarts at the thaw, and a generation change no longer fails them). A
   plugin owner lookup for the WA waits up to 3 s and then answers Unavailable, which the node
   retries after the thaw. Player bindings wait for the thaw as well.
2. **Settle**, 1 s: the commands already at the WA are answered, so their results go into its Final
   or the journal.
   The standby must also have polled since the freeze began (it polls every second). If 3 s pass
   without a poll, it is taken as dead and the swap aborts. The old WA keeps serving, so play resumes
   within seconds instead of waiting with no authority for a replacement to load the world.
3. **Final.** The Gateway closes the WA. Its heartbeat says `WaSwap`, so after the Final global save
   it reports Empty but keeps its process and node link until the swap ends: a regular node whose
   game thread waits on a frozen command cannot serve its copy of the Final, so the promoted WA may
   fetch it from the old one. It then exits without the 90 s hold for draining peers that a cluster
   stop needs.
4. **Promote.** The standby registers as the WA under a new generation, takes over the old slot's data, loads
   the world, restores the Final and replays the journal after it, as any replacement WA does.
5. **Thaw**, once the new WA serves and every node has acknowledged the pause under the new generation. The queued frames go to the new WA, rewritten to its generation. For
   10 s a frame still sent under the old generation is carried over the same way. A node applies a
   new generation on its game thread, which may be the thread waiting for the answer, so it also takes
   an answer under the generation its last heartbeat announced.

The freeze lasts from step 1 to step 5. The operation's result lists the time of each phase in ms
since the freeze (`settledMs`, `askedMs`, `finalMs`, `replicatedMs`, `registeredMs`, `servingMs`, `thawedMs`), the
Final's save id, the number of frames submitted to the link (`queued`) and the number rejected
(`rejected`, including queue overflow). `coalesced` counts identical snapshot retries and periodic
full reports represented by an earlier queued frame from the same origin and epoch. Commands,
chat and delta reports always keep their own queue entries. The Gateway logs it all as `wa_swap thawed ...`.
It paces batches to avoid overflowing the relay's reliable channel. If draining takes more than four seconds it
rejects the remaining backlog at the next batch boundary. Even one rejection fails the operation. Submission alone
cannot prove delivery. A timeout before the old WA closes can abort the swap and resume play. After close, the
simulation is held until failover restores a serving WA and the nodes acknowledge the pause. Only then does the
operation report `swap_failed`; its message names the slot that serves now (`authority=`, `authorityGeneration=`),
which may be the standby (SE-2475). The [maintenance countdown](Maintenance.md) tells players to
stay connected and gives an estimated pause duration.

## The other slot's data (SE-3067)

The voxel journal and the mods' Storage files live on the disk of the World Authority slot that wrote them; the
Registry holds neither. The Registry therefore remembers the data slot: the World Authority slot whose disk has the
current ones. Every promotion of the other slot takes them over, in a swap, after a crash and at a cold start:

1. The registration answer names the data slot's folder (`DataSource`). Before it loads its journal and the world,
   the new WA replaces its own journal and Storage with a copy from there. Journal and base files are never changed
   after they are written, so those are hard links where the file system allows it.
2. It confirms with `POST /registry/world-authority/data`, and only then is its slot the data slot. If it dies before
   that, the next promotion copies from the same source again.
3. In a swap, the old WA seals its journal before it reports Empty, so nothing it acknowledges can miss the copy.
   A node whose voxel change it refuses sends it to the new WA.

Both slots must be on one host, and both builds must support this (admin feature `waDataTransfer=v1` on the Gateway).
The swap is refused otherwise, so an older build cannot be swapped in or out online. If the
source folder is gone at the promotion, the WA logs an error and serves with the data it has.

## The old World Authority

It exits when the swap ends, so the next standby is a new process on the old build in the slot it left.
That is the rollback (SE-2097): swap back to it, then roll the nodes back (`POST /admin/v1/roll/rollback`,
[ManagedDeployment.md](ManagedDeployment.md) "Roll"). Until the release is confirmed the old bundle stays
staged; `POST /admin/v1/roll/confirm` restarts the standby on the new build.

## Under Quasar (SE-2155)

A managed deployment gets the standby as a second World Authority slot
([ManagedDeployment.md](ManagedDeployment.md) "Standby World Authority"); Quasar stages it with
`standby-world-authority-preparation`. Both slots start as standbys and the one with the newest generation is
promoted. A roll restarts the parked standby on the candidate, so the swap moves the World Authority onto
the candidate, and the old slot comes back as the standby on the deployment's revision. A stopping cluster answers the standby's
poll with `Stop`, so it ends with exit code 0 instead of a refusal.

## Test

`Test/mixed_bench.py MIX-WA-STANDBY` swaps a WA on the old build to a standby on the new build, then to
a standby on the old build again, while both nodes send journaled banking transfers and node-1 sends
plugin global commands and both nodes' game threads send a steady burst of banking commands. It checks that no command failed, some were held across the freeze, the new WA
holds every transfer exactly once, every voxel edit made up to the swap and a mod's Storage file (SE-3067), the old WA exited with 0 and the client never reconnected, and it
records each freeze. On polaris (2026-12-01) both freezes took about 11 s, most of it the promoted WA's
world load after its registration (`registeredMs` about 2.7 s, `servingMs` about 10.8 s).
