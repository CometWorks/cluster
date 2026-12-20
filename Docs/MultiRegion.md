# Multi-region clusters

A multi-region cluster runs on a main host and one or more region hosts. A region host sits far
from the main host (the Americas for a cluster hosted in Europe, about 200 ms round trip) and joins
the main host's network over a VPN. It runs nodes of the same cluster and its own relay with its own
Steam server list entry, so its players get local latency except when they play in an area hosted
on the other side.

This page is for operators. It covers what to set up between the hosts, what to open in the
firewalls, how to write the hosts file, what players see, and what to do when the link between the
hosts goes down. The design and its reasoning are in the clustering-plan repository,
`Plan/MultiRegion.md`. The hosts file reference is in
[NodeControl.md, "Regions and gateways"](Gateway/NodeControl.md#regions-and-gateways-se-2194), the
relay protocol in [RelayIpc.md](Gateway/RelayIpc.md).

## Hosts and regions

The **main host** runs ClusterRegistry (the Registry, admission, the balancer and the handover
orchestrator), the World Authority, the main relay (gateway-rs) and nodes. There is exactly one.

A **region host** runs nodes and one region relay (gateway-rs). It has no Registry and no World
Authority. Its relay has its own client ports and logs on to Steam as its own game server.

A **region** is a name in the hosts file. Every host belongs to one region and every relay serves
one region. The main host's region is the home region.

A player's **ingress region** is the region of the relay they connected through. It stays fixed for
the session; it is not guessed from ping or IP. A player whose area is hosted in another region than
their ingress region is on a **cross-region route**: their packets cross the region link once,
between their relay and the node.

The balancer moves an area toward the region of the players in it, and toward its owners' region
when it is empty. A move needs a clear majority held for 120 s, and an area moves between regions at
most once per 10 minutes. Inside a region, balancing works as on one host. Details:
[GlobalLoadBalancing.md](Gateway/GlobalLoadBalancing.md).

## The link between the hosts

### VPN

The cluster expects the hosts to reach each other on private addresses (`internalNetworks`) over a
VPN that the operator provides. The cluster does not encrypt anything between hosts: it treats the
link as trusted, and the per-start tokens (join, admin, executor) only authenticate. Run every
cross-host port below on the VPN interface only.

Keep `internalNetworks` on the VPN subnet. The Steam binds (`gateways[].steam`) are public addresses
or `0.0.0.0` outside it, and the Gateway accepts that. Only a Direct Transport bind must be on
loopback or inside `internalNetworks`.

### Round trip: `regionLink.rttMs`

Set `network.regionLink.rttMs` in the hosts file to the round trip of the VPN path, rounded up
(250 for a link measured at 220 ± 20 ms). It does two things:

- Cross-host timeouts become `base + k × rtt`, where `rtt` is the larger of `rttMs` and the round
  trip a node measures on its own links. The Gateway copies `rttMs` into the cluster-wide handover
  config, so every node, the main-host ones included, allows for the region link's round trip. A
  per-node value is a follow-up.
- The relay IPC between a region relay and the Registry is declared dead after
  `max(10, 3 + 4 × rttMs / 1000)` seconds of silence (10 s at 250 ms).

The cluster was tested at 220 ± 20 ms, and Quasar's management paths also at 500 ms.
With `rttMs` at 50 or more, every node takes the asynchronous save tee on handover whatever
`tee.async` says. A node whose measured round trip to the main host is 50 ms or more does so too.

### What a handover costs across the link

A partition handover with a node on the remote host takes a few round trips of the link on top of
what it takes between two main-host nodes (about 150 ms). The Gateway runs on the main host and
drives every handover, and the target commits only once the source's save copy (the handover tee) is
catalogued by the Registry on the main host. The link-loss takeover depends on that copy, so it
stays.

| Direction | Round trips on the critical path | netem, 220 ± 20 ms (median) |
|---|---|---|
| main → remote | import 2 (the call, the target's grant check with the Registry), commit 1 | 812 ms |
| remote → main | capture 1 (the call; a source in another region gzips its answer, about 4.5 KB, so it fits the first TCP window), the source's answer that its tee is durable 1 (the import on the main node runs meanwhile), source release 1 | 901 ms (before the gzip, when the capture took 2) |
| remote ↔ remote | capture 1, import 2, commit 1 | 997.5 ms |

remote ↔ remote pays one round trip more than main → remote, because the Gateway asks the remote
source for the capture. The sector itself goes from node to node on the remote host. The source's
tee to the Registry takes one round trip and runs alongside the import, so it adds nothing as long
as it ends first. Every direction stays within four round trips of a main-host handover.
`P2-REMOTE-HANDOVER` checks that, and it counts the round trips of each step from the transfer's
state times, so a new serial call across the link fails it. A node checks grants and registers
saves on the Registry connection its heartbeats keep open, because a new connection costs a TCP
handshake, one round trip more ([SE-2221](https://tasks.cometworks.se/tasks/SE-2221)).
The netem medians are from before saves were registered on that connection; until then a remote
source's tee took two round trips and could end after the import.

With a player aboard, the Gateway also moves the client's binding to the target and waits for the
target to adopt the client before it commits. That adds one round trip for a remote target, and for
a main target it is the remote source's detach ack. Medians from `P2-REMOTE-CLIENT-HANDOVER` with
two hosts at 220 ± 20 ms (SE-2237, 472f674):

| Direction | Round trips on the critical path | Total | Client frozen |
|---|---|---|---|
| main → remote | import 2, client 1, commit 1 | 1048 ms | 1067 ms |
| remote ↔ remote | capture 1, import 2, client 1, commit 1 | 1268.5 ms | 1034 ms |
| remote → main | capture 1, client 1 (the remote source's tee and release finish after the client is unfrozen) | 758 ms | 334 ms |

With 1 % packet loss the medians hardly move, but a lost segment costs a retransmission timeout, so
the 95th percentile of a remote target's handover reaches about 1.8 s.

A player who joined through a region relay has that relay drive their node links, from the remote host.
Their handover between two main-host nodes therefore crosses the region link for the client switch:
about four round trips (the source's detach and its ack, then the target's attach and its ack, each
relayed through the remote host). A home player's handover between two main-host nodes crosses it
none. A crew switches in parallel, so a ship with seven players aboard costs about one switch, not
seven.

### What a region player feels

At a 220 ms round trip, a player who joined through the region relay is frozen for about 1.3 s on
every handover between two nodes of their own region. The handover waits on five link round trips:
the capture, the import (two, because the target checks its grant with the Registry on the main
host), the adopt and the commit. The save copy to the main host and the relay switch run during the
import and add nothing. When such a player's partition is on main-host nodes, a handover there
takes about 1.6 s, because the relay switch crosses the link four times. A home player's handover
between two main-host nodes takes about 0.2 s.

How often this happens depends on how players move between partitions. On the Octahedron cluster,
players saw about 1.6 handovers per hour of play with a player aboard, all of them between two
nodes of one host. For a region player that is one 1.3 s freeze roughly every 35 to 40 minutes.

For a first deployment, run one serving node on the region host if its load fits. A region host
with a single serving node has no handovers inside the region at all; its players see only the
cross-region moves, which region affinity keeps rare. Faster region handovers are follow-up work:
[SE-2265](https://tasks.cometworks.se/tasks/SE-2265) (about 0.85 s),
[SE-2266](https://tasks.cometworks.se/tasks/SE-2266) (about 0.6 s) and
[SE-2267](https://tasks.cometworks.se/tasks/SE-2267) (about 0.4 s). A balancer option that keeps a
partition with a player aboard on its region node is
[SE-2268](https://tasks.cometworks.se/tasks/SE-2268).

### MTU: `regionLink.mtu`

Set `network.regionLink.mtu` to the MTU of the VPN path (1380 is a common WireGuard value). The
hosts file check accepts 576 to 9000. Node-link datagrams fit any path MTU of 1072 or more, so
from 1072 up the value changes nothing. Below 1072 the nodes and relays on that link cap their
datagrams at `mtu - 48` bytes ([SE-2220](https://tasks.cometworks.se/tasks/SE-2220)). Unset, or 0
as Quasar writes it, means no cap. The handover and link-loss scenarios passed at 1380; at 576 the control and handover checks
(P1-CTL, P1-HND-03) passed, and link loss was not run.
Check that the VPN does not drop UDP datagrams of the size it reports before going live.

### Bandwidth

No bandwidth figure has been measured on a real link yet. What crosses it:

- **Save copies.** Every save of a partition owned by a region node gets one copy on a main-host
  node, so the main host can take over if the region host is lost. This is the steady bulk traffic,
  proportional to how much the region hosts and how often it saves.
- **Handover snapshots.** An area that moves between hosts crosses once, node to node (about 1 to
  5 MB for a large unit; a test sector was 17 KB). A handover between two region nodes sends no
  sector bytes across the link.
- **World Authority snapshots** (0.5 to 4 MB) reach every node through the main relay's node links.
- **Player traffic** of cross-region routes, and the small relay IPC (joins, session updates).

The relay IPC socket uses 8 MiB buffers, sized for 100 Mbit/s at 250 ms.

## Ports

B is the host's port base (`network.portBase` or `hosts.<h>.portBase`, default 0), i is a node
slot on the host (1 to `portSlots`, default 16), and k is the region relay's index among the
non-main entries of `gateways`, counted from 0. The numbers are those of a `cluster start` with a
hosts file. A Quasar-managed deployment lays its ports out differently; Quasar's setup page lists
the rules for each host.

### Facing players

| Host | Port | Protocol | What |
|---|---|---|---|
| Main host | `gateways[main].steam` (27016) | UDP, from the internet | Steam game and query port of the main relay |
| Region host | `gateways[region].steam` (its own port) | UDP, from the internet | Steam game and query port of the region relay |
| either | `27116+B` | UDP | Direct Transport, test builds only (`CLUSTER_ALLOW_TEST_ACCEPT_ALL`), never on a public interface |

### Between the hosts (VPN only)

| To | Port | Protocol | From | What |
|---|---|---|---|---|
| Main host | `27216+B+k` | TCP | region relay k | relay IPC to the Registry (the relay connects) |
| Main host | `27316+B` | TCP | region nodes | shared storage service: plugins' records and blobs ([SharedStorage.md](Gateway/SharedStorage.md)) |
| Main host | `29416+B` | TCP (HTTP) | region nodes, region relay host's `cluster-hostd` | Gateway control: the Registry, node registration and heartbeats, saves catalogue |
| Main host | `28416+B+i` | UDP | region relays | node links to main-host nodes (every relay links to every node) |
| Main host | `29416+B+i` | TCP (HTTP) | region nodes | node control: save copies, node-to-node handover fetch |
| Region host | `28416+B+i` | UDP | main relay, other region relays | node links to region nodes |
| Region host | `29416+B+i` | TCP (HTTP) | main host (Gateway, nodes), other region nodes | node control: the Gateway drives the node, save copies, handover fetch, player chat |
| Region host | 22 | TCP (ssh) | main host | `cluster start`/`stop` stage files and start `cluster-hostd` over ssh |

Every relay keeps a node link to every node, so the main relay's links to region nodes and a
region relay's links to main-host nodes cross the region link. Rule of thumb for the firewall on
each host: from the other hosts' VPN addresses, allow UDP `28416+B+1` to `28416+B+portSlots`, TCP
`29416+B` to `29416+B+portSlots`, TCP `27216+B` and up on the main host for the region relays, TCP
`27316+B` on the main host for the storage service, and ssh. A two-host test bed was blocked by exactly these: its ufw rules opened the node ranges to one
other host only.

## Hosts file

The hosts file stays version 2. A two-region example (the main host `eu1`, the region host `us1`):

```json
{"version": 2, "gateway": "eu1", "worldAuthority": "eu1",
 "network": {"internalNetworks": ["10.8.0.0/24"], "portBase": 0,
             "regionLink": {"rttMs": 250, "mtu": 1380, "holdSeconds": 180}},
 "regions": {"eu": {"reserve": 8}, "us": {"reserve": 4, "displayName": "US East"}},
 "regionNotice": {"enabled": true, "delaySeconds": 30, "repeatSeconds": 600},
 "gateways": [
   {"host": "eu1", "steam": "0.0.0.0:27016", "publicAddress": "203.0.113.10", "serverName": "Octahedron"},
   {"host": "us1", "steam": "0.0.0.0:27016", "publicAddress": "198.51.100.7", "serverName": "Octahedron US"}],
 "hosts": {
   "eu1": {"region": "eu", "address": "10.8.0.1", "ssh": "local", "serving": 6, "spares": 1},
   "us1": {"region": "us", "address": "10.8.0.2", "ssh": "cluster@10.8.0.2", "serving": 2, "spares": 1}}}
```

The host entries need the rest of their usual fields (`runRoot`, `serverEnv`, `portSlots` and so
on, see NodeControl.md). The region keys:

| Key | Meaning (default) |
|---|---|
| `hosts.<h>.region` | the host's region, `[a-z][a-z0-9-]{0,15}` (the gateway host's region, else `home`) |
| `regions.<r>.reserve` | player slots kept free for players joining through this region's relay (0) |
| `regions.<r>.displayName` | the region's name in the chat notice and in Quasar (the name in capitals) |
| `gateways[]` | one relay per entry; the gateway host's entry is the main relay, every other one a region relay that `cluster-hostd` starts on its host |
| `gateways[].steam` | Steam bind `ip:port`. A region relay without it has no Steam entry |
| `gateways[].direct` | Direct Transport bind, or `true` for `<address>:27116+B` (test builds only) |
| `gateways[].publicAddress` | the public IP players reach this Steam entry on, for the SE-2088 check |
| `gateways[].serverName` | the browser name (the admission name plus ` <REGION>` for a region relay) |
| `network.regionLink.rttMs` | round trip of the region link in ms, 0 to 5000 (0); 0 to 2000 in a managed deployment |
| `network.regionLink.mtu` | MTU of the VPN path, 576 to 9000; below 1072 it caps node-link datagrams at `mtu - 48` (none: no cap) |
| `network.regionLink.holdSeconds` | the link-loss window, 0 to 3600 (180); 10 to 3600 in a managed deployment |
| `regionNotice` | the cross-region chat notice: `enabled` (true), `delaySeconds` (30), `repeatSeconds` (600), `awayText`, `backText`, `pausedText`, `resumedText`, `reconnectGraceSeconds` (120) |

`cluster` refuses a file that breaks these rules: one gateway per host and per region, an entry for
the gateway host, a gateway in every region that has serving nodes, distinct server names, and no
two Steam entries on one public address and port. The World Authority stays on the gateway host.

A managed deployment (Quasar, through `Cli/managed_deployment.py`) has tighter limits: Quasar and
the bundle take `rttMs` 0 to 2000 and `holdSeconds` 10 to 3600. The bundle checks each region's
name and `reserve`, but not unknown `regions.<r>` keys or `displayName`.

From the hosts file, `cluster start` writes the Gateway's `--region-relays` file (each relay's
`ipcListen`, Steam and Direct binds, `holdSeconds` and `deadSeconds`, plus `regions`,
`regionNotice` and `regionLink.rttMs`) and starts each region relay on its host with
`--ipc tcp://<main address>:27216+B+k`, its token in `CLUSTER_RELAY_TOKEN`. A region host without a
relay of its own can still get a link-loss window through `CLUSTER_REGION_LINK_HOSTS=host[=seconds]`
on the Gateway ([EnvVars.md](Gateway/EnvVars.md)).

## Steam

Every relay with a `steam` bind logs on as its own GameServer and gets its own server list entry.
A region relay always logs on anonymously: a Steam game server login token allows one logon at a time and belongs to
the main relay, so a region relay ignores `CLUSTER_STEAM_LOGIN_TOKEN` ([EnvVars.md](Gateway/EnvVars.md#steam-login-token)).
Each entry shows the whole cluster: every player online and the cluster-wide player cap, with the
shared tags, mods and rules. A player picks the entry of their region; the entry decides their
ingress region.

Give each relay its own public IP. Never run two GameServers on one public IP and port: in SE-2088
a second server on the live server's IP and port 27016 took the live entry off the browser for
about two minutes. Two entries on one IP with different ports list apart. The hosts file check
enforces this inside one cluster, and treats two entries without `publicAddress` as being on the
same address. Across clusters behind one NAT it is up to the operator; Quasar's setup warns when a
configured port already answers on that IP.

A relay leaves the server list at once when it stops cleanly or when its link-loss hold runs out.
No region relay has logged on to Steam on a real second host yet; the first one is part of the
deployment follow-up ([SE-2218](https://tasks.cometworks.se/tasks/SE-2218)).

## What players see

Players on their own region's relay, in an area hosted in their region, play at local latency.

A player whose area is hosted in the other region plays at the region link's round trip. After 30 s
on such a route they get one chat line: "You are in an area hosted in EU. Your latency is higher
until it moves to your region." When the area is back in their region for 30 s: "Your area is
hosted in your region again." Each line goes out at most once per player per direction every
10 minutes. Both texts, the delay and the repeat interval are in `regionNotice`; `enabled: false`
turns the notice off.

A player frozen by a region link cut (below) gets "Your area is paused while the server recovers
from a network problem between regions." once, also when they join while it lasts, and "Your area
is running again." when it moves again. These are `pausedText` and `resumedText`.

Joins fill one cluster-wide cap (`memberLimit`). A region's `reserve` keeps that many slots free for
players joining through its relay while fewer of them are online. A join that would take a slot
reserved for another region is refused as server full, and the Gateway logs "All open slots are
reserved for players of other regions". Admins, reserved ids and priority players skip the reserve
as they skip the cap. A player who reconnects within `reconnectGraceSeconds` keeps their slot.
Reserves that add up to the cap leave nothing for a region without one: with `memberLimit` 16 and
two regions reserving 8 each, the first player of a third region is refused while those reserves are
not filled. This works as designed; `cluster start` and Quasar's region check warn about it.
Bots (the sebot client id range) have no region. The client does not show the reason for a refused
join and retries every 5 s ([SE-2214](https://tasks.cometworks.se/tasks/SE-2214)).

While a region relay has lost the main host (below), it refuses new joins on its entry.

## Link loss

When the main host hears from no node of a region host for a lease TTL, the Registry opens a
link-loss window for that host, `holdSeconds` long (180 s by default). During the window:

- The region host's nodes keep their leases and partitions; nothing is recovered elsewhere.
- No handover goes into or out of the region host, and balancing pauses cluster-wide with the
  reason `link-loss <host>`.
- The region nodes pause their simulation one lease TTL after their last answered heartbeat and
  run on when the link is back ([SE-2340](https://tasks.cometworks.se/tasks/SE-2340)). A node
  cannot tell a cut of its whole host, which the window covers, from a cut of its own, after which
  the Registry gives its partitions away. World Authority commands (bank, factions) wait in their
  outboxes and go out when the link is back.
- The region relay keeps the sessions of its players on region nodes, who freeze with the paused
  nodes and continue when the link is back. It refuses new joins.
- Players routed across the cut, either way, freeze. The relays keep their sessions; the Gateway
  holds them instead of reconnecting them.
- The main host's own players are not affected.
- A handover cut off half way, whose target has already taken the import, keeps its source frozen
  with its clients aboard instead of rolling back ([SE-2235](https://tasks.cometworks.se/tasks/SE-2235)).
  The Gateway logs `source-held` for it. It settles when the link comes back, or, once
  `holdSeconds` have passed since `source-held`, the target is declared dead and the source resumes.
  While the target's host is inside its window, the window decides instead: its end declares the
  target dead ([SE-2365](https://tasks.cometworks.se/tasks/SE-2365)).

If the link comes back inside the window, the window closes, the relay reconnects and reconciles
its sessions, held clients are re-attached and frozen players continue. Balancing resumes after
30 s of quiet. A cut within those 30 s continues the old window, so a flapping link cannot hold a
host forever. The region relay, the Gateway's hold of the relay's sessions and the nodes' hold of
their clients continue their earlier hold the same way, so no player stays on a node the continued
window has declared dead ([SE-2364](https://tasks.cometworks.se/tasks/SE-2364)). Their own earlier
hold may also have ended before the return, or never started when the window opened because the
region's nodes restarted together, so while the link is up the Gateway tells the region relay when
the window it would continue ends; a cut in the quiet ends the relay's hold 5 s before that
([SE-2417](https://tasks.cometworks.se/tasks/SE-2417)). Nothing is lost.
The window is kept with the Registry state, so a Gateway restart during a cut neither ends nor
restarts it ([SE-2367](https://tasks.cometworks.se/tasks/SE-2367)). The Registry writes the window
to disk at once when it opens, resumes or runs out, so this holds after a Gateway crash as well
([SE-2444](https://tasks.cometworks.se/tasks/SE-2444)).

Size `holdSeconds` for the cuts the link really has, including planned ones such as a home
connection that goes down for a minute or two every night. The window ends about 10 s plus
`holdSeconds` after the cut starts (the lease TTL and the relay link's silence limit are 10 s each).
If the link comes back and drops again within the 30 s of quiet, the second cut gets only what was
left of the first window. With the default 180 s, a daily 2-minute cut leaves about 60 s for such a
second drop; 300 s leaves about 180 s. A longer window delays the takeover in a real outage, and it
also raises the held-source floor below, so a hung handover source keeps its players paused longer.
A daily cut also lapses the region host's leases every day, which pauses balancing until 30 s after
the link is back.

If the window runs out, the Registry declares the region host's nodes dead and main-host nodes
recover their partitions from the main-host save copies. Those areas roll back to their last save
before the cut (about a minute with the adaptive save clock), and whatever the region nodes
simulated during the window is lost. Units ([SE-2837](https://tasks.cometworks.se/tasks/SE-2837)) need no
copies for this: their saves are rows of the Registry on the main host, each committed before its
owner was told it is kept, so the main-host nodes resume them from the last save before the cut
([SE-2942](https://tasks.cometworks.se/tasks/SE-2942)). The relays end the held sessions; players reconnect and land on
the recovered areas. When the region host comes back, its nodes are refused (409 on their
heartbeat), stop, and `cluster-hostd` restarts them as spares.

A hung source is handled the same way. When a handover's source stops answering its control
endpoint while its heartbeats go on, so its lease stays live (a wedged process, a firewall dropping
only its control port), the players already moved to the target wait for the source's durable tee
with the paused line. The Gateway logs `tee-waits-for-source`. It waits up to the cap: the larger of
the lease TTL and the held-source floor, which is the longest region `holdSeconds`, or
`CLUSTER_HELD_SOURCE_SECONDS` when that is larger. Past the cap the Gateway declares the whole
source node dead (`tee-source-capped`) and the handover rolls back. This is the designed trade-off:
a node that cannot answer cannot be trusted with its partitions, so all of them are recovered from
their last save on other nodes. Every other player on that node is reconnected too ("node-dead"),
and what happened on its partitions since their last save is lost, such as a ship's last move. A
player's rejoin waits until the recovering node has loaded the save, so it comes back to its own
character, seated if it was seated in the save.

What to do:

1. Watch `GET /admin/v1/regions` (or Quasar's Regions view). `linkLoss[]` shows per region host its
   `state` (`up`, `held`, `lost`), `holdSecondsLeft`, `openedAt` and `resumedAt`. `regions[].relay`
   shows the relay's IPC state (`up`, `held`, `lost`) and its Steam logon, and `balancingPaused` the
   pause reason.
2. While the window is open, fix the VPN. Do not restart the region relay: a relay restart drops
   its clients.
3. If the outage will outlast the window and the main host has the capacity, let the window run out:
   the main host takes over. For a longer window, raise `holdSeconds`; the Gateway and the relays
   read it when they start.
4. After a takeover, check that the region host's nodes came back as spares and that its relay logged
   on to Steam again.

## Rollback switches

These handover-config keys (`PUT /admin/v1/handover-config`, see
[AdminAPI.md](Gateway/AdminAPI.md)) bring back the earlier behavior if a new path misbehaves. Turning
one off on a cluster with a region host costs a round trip per call on the game thread of a remote
node, which drops its sim speed far below 1 at 220 ms.

| Key | Default | Off means |
|---|---|---|
| `wa.asyncCommands` | `true` | a regular node waits on its game thread for every World Authority command (banking, factions, identities, ship storage, contract accept, finish and fail, the offline accounting clock) |
| `store.asyncPayments` | `true` | a store trade waits for its payment at the World Authority |
| `handover.fetch` | `auto` | `direct`: the target node always fetches the sector from the source; `auto`: direct when both nodes are on the same host and it is not the gateway's (SE-2221: across the link the Gateway carries the sector inside the capture or the import, which costs fewer round trips than the target's own fetch); `via-gateway`: the Gateway carries every sector |
| `tee.async` | `false` | on: every node takes the asynchronous handover save tee. With `regionLink.rttMs` at 50 or more every node takes it anyway, and so does a node that measures 50 ms or more to the main host |

## Known limits and follow-ups

- The relay IPC round trip (p50, p99) is not measured; `links[].rttP50Ms` and `rttP99Ms` in
  `/admin/v1/regions` are null, so Quasar's RTT alert cannot fire. Timeouts use `rttMs` and the
  node links' own measurements ([SE-2273](https://tasks.cometworks.se/tasks/SE-2273)).
- The World Authority outbox settles about 4 commands per second at 220 ms, in order. Normal play
  (about 0.2 store trades per second on the live cluster) is far below that
  ([SE-2204](https://tasks.cometworks.se/tasks/SE-2204)).
- On a node that loses a race for a contract, Finish or Fail and their mod callbacks run locally
  before the World Authority refuses them; only the payments and the reputation change are skipped.
- `regionLink.rttMs` is cluster-wide. With a region host set up, main-host nodes also scale their
  cross-host timeouts by it and take the asynchronous handover save tee, as in the acceptance runs.
  A per-node value is a follow-up ([SE-2274](https://tasks.cometworks.se/tasks/SE-2274)).
- Offline loads are not region aware ([SE-2207](https://tasks.cometworks.se/tasks/SE-2207)).
- Quasar's `regionNotice` fields come with its region follow-ups
  ([SE-2213](https://tasks.cometworks.se/tasks/SE-2213)); until then Quasar deployments use the
  defaults. Stopping Quasar.Host leaves region relays to the system's kill
  ([SE-2206](https://tasks.cometworks.se/tasks/SE-2206)).
- In a managed deployment, every region host should run a region relay. A region host without one
  gets no link-loss window, so a cut recovers its partitions instead of holding them
  ([SE-2272](https://tasks.cometworks.se/tasks/SE-2272)).
- A refused join shows no reason on the client ([SE-2214](https://tasks.cometworks.se/tasks/SE-2214)).
- While a handover waits for a source that stopped answering, the client adopted on the target
  sees the "paused" line only when the handover commits or rolls back, together with the "running
  again" line: up to the 60 s cap late. The open switch holds every server packet until then, the
  line included. Paused lines at a held or re-adopted source arrive on time
  ([SE-2270](https://tasks.cometworks.se/tasks/SE-2270)).
- A region player's handover inside their region freezes them for about 1.3 s (see "What a region
  player feels"). Faster region handovers are follow-ups
  ([SE-2265](https://tasks.cometworks.se/tasks/SE-2265),
  [SE-2266](https://tasks.cometworks.se/tasks/SE-2266),
  [SE-2267](https://tasks.cometworks.se/tasks/SE-2267)).
- The acceptance runs used one machine with delay added (`tc netem`, or two network namespaces
  joined by a WireGuard tunnel with `CLUSTER_MR_TUNNEL=wg`) and two separate machines joined by a
  real WireGuard tunnel at 110 ± 10 ms each way. No run used a real Steam logon of a second relay.
  The Octahedron deployment, its rehearsal on a test cluster with a second host, and the real
  remote host are [SE-2218](https://tasks.cometworks.se/tasks/SE-2218).
