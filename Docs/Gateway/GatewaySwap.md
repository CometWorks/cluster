# Gateway update by quick reconnect (SE-2104)

An online roll-out (SE-2093) moves the nodes onto a new build by rotation and the World Authority by a swap
([WorldAuthoritySwap.md](WorldAuthoritySwap.md)). The Gateway can't be handed over like that: it holds every
client connection. A Gateway swap replaces the Gateway process by another build within seconds while the nodes and
the World Authority keep their processes alive under a [maintenance pause](Maintenance.md). Every client reconnects once, and its character waits in the world meanwhile.

## What has to survive

- **The nodes.** They already ride out a Gateway restart: the registry is on disk, the restarted Gateway reuses the
  start generation and holds lease expiry for a lease TTL, and the new process restores the maintenance pause.
  While the old process closes its control listener, requests on open connections get a 404 or an empty 200 from .NET
  itself. A node takes both for no answer and asks again (SE-3452, SE-3453).
- **The global commands.** The command journal lives in the Gateway's memory only, and a command in flight to the
  World Authority goes through the Gateway. A swap therefore freezes the commands, has the World Authority write a
  global save after the last one, and the nodes send their unanswered commands again to the new process.
  A Gateway restarted without a swap (a crash, a supervisor restart) has no such save. The World Authority sees the
  new process in its heartbeat, or when the new process refuses an append meant for the old one, and appends its
  entries since its last registered save to it again (SE-2414). Only a World Authority that dies before that loses them.
- **The clients.** Their connections end with the process. The old Gateway sends each one the "host left" control
  message before it exits, so the client reconnects by itself.

## The swap

`POST /admin/v1/gateway/swap` (`{revision?, compatibility?, maxFreezeSeconds?}`, default and maximum 120 s)
refuses with 409, changing nothing, unless the World Authority serves and every regular node keeps its commands
through a swap (`gateway-swap` in its contract, [Compatibility.md](../Compatibility.md)). With `compatibility`, the
contract of the new build, it also refuses when that build would not run next to this Gateway's registry or next to
any live node. Then it runs as an operation:

1. **Pause simulation** and collect game-thread acknowledgments. **Freeze commands**, as in a World Authority swap: the regular nodes' frames for the World Authority are queued and the
   heartbeat says `GlobalFreeze`, so the nodes hold their commands.
2. **Settle**, 1 s: the commands at the World Authority are answered.
3. **Save.** The Gateway asks the World Authority for a global save (`/cluster/global-save-capture`) and waits until
   it is registered and a node besides the World Authority holds a copy. Nothing in the journal is newer.
4. **Hand over.** With `revision`, the registry records that the next Gateway may start this start generation from
   the bundle of that revision (`GatewayRevision`, [ManagedDeployment.md](ManagedDeployment.md)). The Gateway writes
   `gateway-swap.json` beside the registry, completes the operation, checkpoints the registry, sends every client the
   reconnect message and exits with 0. The frames it queued are dropped.
5. **Restart.** The supervisor starts the new build. Quasar.Host does that as soon as the old process exits, having
   verified the new bundle while the old one ran.
6. **Resume.** The new Gateway reads `gateway-swap.json` before any node link comes up and starts frozen. It thaws
   once the World Authority serves, all active nodes have linked again and all have acknowledged the new pause ID.
   The timeout alone never releases the hold. It deletes both markers on success.

A node sees the new process by its `GatewayInstance` in the heartbeat. While the freeze holds, it sends its
unanswered commands again at every heartbeat of the new Gateway and whenever its link comes back. A command it
could not send because the link was down waits for that as well. The World Authority's ledger replays the first
result for a repeated operation id, so a command that arrives twice still runs once.

`GET /admin/v1/gateway/swap` shows this process (`instance`), whether a swap runs or the commands are frozen, the
deployment's revision, the revision the Gateway was swapped onto, and the last swap's phases in ms since the freeze
(`settledMs`, `savedMs`, `replicatedMs`, `exitMs`, then `startedMs` and `thawedMs` from the new process;
`freezeMs` is the whole freeze). The Gateway logs `gateway_swap exiting ...` and `gateway_swap thawed ...`.

If something fails before step 4 the Gateway thaws and keeps running. If the new build refuses to take over (its
own check, [Compatibility.md](../Compatibility.md)) or does not come up, the supervisor starts the old build again,
which resumes the freeze the same way.

## The swap back

The rollback is the same operation onto the old build. A Gateway that starts the generation from the deployment's
own bundle clears `GatewayRevision`, so the candidate needs a new swap before it may start again. A full-stop update
starts a new generation, which clears it too.

## Clients

Every client drops back to the main menu and joins again by itself:

- **Direct Transport.** The client sees its link close, waits 5 s at the main menu and joins the same address,
  which the new process serves (Direct Transport 1.1.3.0, `DirectClient` rejoin). Measured on the bench below.
- **Steam.** The old Gateway sends the vanilla "host left" message. The game's `MyGuiScreenServerReconnector` pings
  the last session's address and joins whatever GameServer answers there, so a new SteamID after an anonymous logon
  does not stop it. With `CLUSTER_STEAM_LOGIN_TOKEN`, a Steam game server login token created for app 244850 at
  steamcommunity.com/dev/managegameservers, the GameServer keeps its SteamID across a swap, which keeps the players'
  favorites and server history pointing at it. Not yet tried with Steam clients: the test hosts have no Steam
  client slot.

Behind gateway-rs (`--relay external`) the clients' connections and the GameServer live in gateway-rs, which a
swap of ClusterRegistry alone does not restart.

### One logon per login token

A Steam game server login token allows one logon at a time: when a second GameServer logs on with it, Steam ends the
first one's session. A swap never has two Gateways logged on with the token at once:

- **In-process Steam frontend.** The old process logs its GameServer off (`SteamFrontend.Dispose`:
  `SetAdvertiseServerActive(false)`, `LogOff`) in its `Stop` before it exits, and the supervisor starts the new build
  only once it has exited (Quasar.Host as soon as it exits, step 5). The swap back, and the restart of the old build
  when the new one does not come up, follow the same order.
- **External relay (gateway-rs).** The GameServer belongs to gateway-rs, which a swap of ClusterRegistry leaves
  running: there is no second logon at all, and the SteamID stays the same even with an anonymous logon. gateway-rs
  itself is only ever restarted after its process ended (`gateway_supervisor.py`, Quasar.Host).
- **A process that died without logging off** (a crash, SIGKILL, `ExitOnSigterm`): Steam may still count its session
  until the connection times out. The next process's logon with the same token ends that session, which belongs to a
  process that no longer exists. That is harmless and needs no handling.

Two live processes on one token do not happen in a swap, but would by misconfiguration: two clusters, or a region
relay, given the same token. The region relay case is closed (it ignores the token, [EnvVars.md](EnvVars.md#steam-login-token));
another cluster needs its own token. Each logon would end the other's session and Steam logs on again by itself, so
the two take turns. The admin status shows it as `steamLogon` alternating between `Connected` and `Connecting` with
`lastResultName` `LogonSessionReplaced` or `LoggedInElsewhere`, or as `Failed` with the reason code `steamLogonFailed`
([AdminAPI.md](AdminAPI.md#steam-logon)).

The [maintenance countdown](Maintenance.md) explains the reconnect and its expected duration.

## Test

`Test/mixed_bench.py MIX-GW-SWAP` runs the World Authority and both nodes on the new build with the Gateway on the
old one and two clients in game. It swaps the Gateway onto the new build while both nodes send journaled banking
transfers, plugin global commands and game-thread banking bursts, then back. It starts the next Gateway process the
way Quasar.Host does, and checks that the swap succeeded, the old process exited with 0, the new one thawed with every
node linked, no node restarted, no command failed and some were held, the World Authority holds every transfer exactly
once, and both clients are back in their characters without help. It records the freeze and each client's outage:
from its world unloading to its world loaded again with the character alive.

On factory@nas (2026-12-06, cluster 0.3.49 against the same build with a changed Gateway log line, Direct Transport
1.1.3.0) both swaps passed. The global commands were frozen for 4.0 s and 4.2 s, of which the global save and its
copy took about 0.5 s and the old process exited 2 s after the freeze; the new process started 3.1 to 3.4 s after it
and thawed within 1 s. The Gateway admitted the clients again 5 to 6 s after the swap began. Each client was back in
its character 45.7 to 48.4 s after its world unloaded: the 5 s rejoin delay, then reloading the world on a busy test
host. The Gateway held 4 to 8 frames; each node sent its 2 unanswered commands again, on relinking and on the new
process's heartbeat, and the World Authority still ran each once. No command failed.
