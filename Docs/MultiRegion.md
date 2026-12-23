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

The **main host** runs ClusterRegistry (the Registry, admission and the Gateway's unit control
loop), the World Authority, the main relay (gateway-rs) and nodes. There is exactly one.

A **region host** runs nodes and one region relay (gateway-rs). It has no Registry and no World
Authority. Its relay has its own client ports and logs on to Steam as its own game server.

A **region** is a name in the hosts file. Every host belongs to one region and every relay serves
one region. The main host's region is the home region.

A player's **ingress region** is the region of the relay they connected through. It stays fixed for
the session; it is not guessed from ping or IP. A player whose area is hosted in another region than
their ingress region is on a **cross-region route**: their packets cross the region link once,
between their relay and the node.

The Gateway's region tier moves a player's body, and the unit the player is aboard, toward the
player's region; the units near a player follow the player's node by placement. A move needs a clear
majority held for 120 s, and a group moves between regions at most once per 10 minutes. Inside a
region, units spread as on one host. Details: [GhostGrids.md, "Region tier"](GhostGrids.md#region-tier).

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
  trip a node measures on its own links. The Gateway copies `rttMs` into the cluster-wide config
  (`regionLink.rttMs`), so every node, the main-host ones included, allows for the region link's round trip. A
  per-node value is a follow-up.
- The relay IPC between a region relay and the Registry is declared dead after
  `max(10, 3 + 4 × rttMs / 1000)` seconds of silence (10 s at 250 ms).

The Gateway measures the round trip of each region relay's link with a heartbeat per second and reports
p50 and p99 of the last 2 minutes as `links[].rttP50Ms` and `rttP99Ms` in `/admin/v1/regions`. The
heartbeats share the connection with the control messages and client data, so waits behind bulk
data show up in p99 ([SE-2273](https://tasks.cometworks.se/tasks/SE-2273)). Quasar raises `rtt_high` when p99 stays over twice `rttMs` for 5
minutes; with `rttMs` 0 it never does. The timeouts do not use this measurement.

The cluster was tested at 220 ± 20 ms, and Quasar's management paths also at 500 ms.

### What a flip costs across the link

A unit moves between nodes by a flip ([GhostGrids.md, "The flip"](GhostGrids.md#the-flip)). The
Registry grants the unit before the flip, and the target holds a shadow of it, fed by the owner's
shadow stream, so the flip itself needs no round trip to the Registry: the owner announces the
release time T `flip.leadMs` (500 ms) ahead, and the target starts on the final state. Players aboard
go with the unit, and the Gateway moves their sessions to the target. In the near-field bench a flip
skipped 12 ms of sim time with no delay, 34 ms inside a region and 118 ms across regions
([SE-2864](https://tasks.cometworks.se/tasks/SE-2864)).

For a first deployment, run one serving node on the region host if its load fits. A region host
with a single serving node has no flips inside the region at all; its players see only the
cross-region moves, which the region tier keeps rare.

Placement also moves a unit across the link when it is about to touch a unit of the other region,
so that the two collide and dock like units of one node
([GhostGrids.md, "Placement"](GhostGrids.md#placement)). Its players then play across the link
until the region tier takes the unit home.

### MTU: `regionLink.mtu`

Set `network.regionLink.mtu` to the MTU of the VPN path (1380 is a common WireGuard value). The
hosts file check accepts 576 to 9000. Node-link datagrams fit any path MTU of 1072 or more, so
from 1072 up the value changes nothing. Below 1072 the nodes and relays on that link cap their
datagrams at `mtu - 48` bytes ([SE-2220](https://tasks.cometworks.se/tasks/SE-2220)). Unset, or 0
as Quasar writes it, means no cap. The handover and link-loss scenarios of the partition build passed at 1380; at
576 its control and handover checks (P1-CTL, P1-HND-03) passed, and link loss was not run.
Check that the VPN does not drop UDP datagrams of the size it reports before going live.

The game's state packets are cut to what fits into one unreliable node-link packet (`StateSyncSizePatch`). A larger one
would go as a reliable packet in two parts, and only 32 of those fit into a round trip.
A client has at most 200 of them unanswered (`StateSyncWindowPatch`), because the game numbers them with one byte. The game
sends up to 420 a second, so a round trip above about 480 ms makes that slower.

### Bandwidth

No bandwidth figure has been measured on a real link yet. What crosses it:

- **Unit saves.** Every auto-save of a unit a region node simulates goes to the Registry on the
  main host, so the main host can take over if the region host is lost. Every host also keeps
  copies of every unit's save, so a region host fetches the saves of the whole world across the
  link, within its budget (`CLUSTER_UNIT_COPY_BYTES_PER_SECOND`, 1 MiB/s by default). This is the
  steady bulk traffic.
- **Shadow streams and ghost feeds.** A unit granted to a node on the other host streams its states
  to the target's shadow until the flip, and a ghost of a grid simulated on the other host follows
  its owner's movement feed. A flip between two region nodes sends nothing across the link.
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
| Main host | `29416+B` | TCP (HTTP) | region nodes, region relay host's `cluster-hostd` | Gateway control: the Registry, node registration and heartbeats, unit saves and their copies |
| Main host | `28416+B+i` | UDP | region relays | node links to main-host nodes (every relay links to every node) |
| Main host | `29416+B+i` | TCP (HTTP) | region nodes | node control: ghost feeds, shadow streams and flips between nodes |
| Region host | `28416+B+i` | UDP | main relay, other region relays | node links to region nodes |
| Region host | `29416+B+i` | TCP (HTTP) | main host (Gateway, nodes), other region nodes | node control: the Gateway drives the node, ghost feeds, shadow streams and flips, player chat |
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

- The region host's nodes keep their leases and units; nothing is reassigned elsewhere.
- The Registry refuses grants into or out of a held node and loads onto one, placement leaves its
  units be, and the region tier pauses cluster-wide with the reason `link-loss <host>`.
- The region nodes pause their simulation one lease TTL after their last answered heartbeat and
  run on when the link is back ([SE-2340](https://tasks.cometworks.se/tasks/SE-2340)). A node
  cannot tell a cut of its whole host, which the window covers, from a cut of its own, after which
  the Registry gives its units away. World Authority commands (bank, factions) wait in their
  outboxes and go out when the link is back.
- The region relay keeps the sessions of its players on region nodes, who freeze with the paused
  nodes and continue when the link is back. It refuses new joins.
- Players routed across the cut, either way, freeze. The relays keep their sessions; the Gateway
  holds them instead of reconnecting them.
- The main host's own players are not affected.
- A flip cut off half way leaves the unit frozen on both sides until the Registry can tell which
  node started it ([GhostGrids.md, "The flip"](GhostGrids.md#the-flip), "Frozen units").

If the link comes back inside the window, the window closes, the relay reconnects and reconciles
its sessions, held clients are re-attached and frozen players continue. The region tier resumes
after 30 s of quiet. A cut within those 30 s continues the old window, so a flapping link cannot hold a
host forever. The region relay, the Gateway's hold of the relay's sessions and the nodes' hold of
their clients continue their earlier hold the same way, so no player stays on a node the continued
window has declared dead ([SE-2364](https://tasks.cometworks.se/tasks/SE-2364)). Their own earlier
hold may also have ended before the return, or never started when the window opened because the
region's nodes restarted together, so while the link is up the Gateway tells the region relay when
the window it would continue ends; a cut in the quiet ends the relay's hold 5 s before that
([SE-2417](https://tasks.cometworks.se/tasks/SE-2417)). No unit or save is lost.

A link counts as lost 10 to 30 s into a cut (the relay gives up on a reliable packet after 10 s, both
ends on a silent link after 30 s). What a node sent to a held client in the cut before it noticed is
gone; later packets wait for the link. The game sends each part of a grid and each removal once. So a
grid half sent at the cut stayed missing for that client while in range, and a player who respawned
kept the respawn screen, which waits for every grid the client still expects. After the return the
node now repairs both (`ResumedClientView`, off with `control.resumeResendSeconds` = 0):

- It repeats the removals of the last 40 s before it noticed the loss, and logs
  `resumed client ID: sent N removal(s) again`.
- It sends again what was pending at the return, once none of that moved for
  `control.resumeResendSeconds` plus the time its size takes at 50 KB/s, 40 s at most. It logs
  `resumed client ID: sent N pending replicable(s) again`. A slow client that is still receiving a
  grid is left alone.

Other one-time messages lost in those seconds (a sound, a chat line, a block's one-time event) are not repeated.

The window is kept with the Registry state, so a Gateway restart during a cut neither ends nor
restarts it ([SE-2367](https://tasks.cometworks.se/tasks/SE-2367)). The Registry writes the window
to disk at once when it opens, resumes or runs out, so this holds after a Gateway crash as well
([SE-2444](https://tasks.cometworks.se/tasks/SE-2444)).

Size `holdSeconds` for the cuts the link really has, including planned ones such as a home
connection that goes down for a minute or two every night. The window ends about 10 s plus
`holdSeconds` after the cut starts (the lease TTL and the relay link's silence limit are 10 s each).
If the link comes back and drops again within the 30 s of quiet, the second cut gets only what was
left of the first window. With the default 180 s, a daily 2-minute cut leaves about 60 s for such a
second drop; 300 s leaves about 180 s. A longer window delays the takeover in a real outage.
A daily cut also lapses the region host's leases every day, which pauses the region tier until 30 s
after the link is back.

If the window runs out, the Registry declares the region host's nodes dead and reassigns their
units to main-host nodes. Their saves are rows of the Registry on the main host, each committed
before its owner was told it is kept, so the main-host nodes resume them from the last save before
the cut ([SE-2942](https://tasks.cometworks.se/tasks/SE-2942)), at most `unit.saveSeconds` (120 s)
old. Whatever the region nodes simulated during the window is lost. The relays end the held
sessions; players reconnect and land on the recovered units. When the region host comes back, its nodes are refused (409 on their
heartbeat), stop, and `cluster-hostd` restarts them as spares.

What to do:

1. Watch `GET /admin/v1/regions` (or Quasar's Regions view). `linkLoss[]` shows per region host its
   `state` (`up`, `held`, `lost`), `holdSecondsLeft`, `openedAt` and `resumedAt`. `regions[].relay`
   shows the relay's IPC state (`up`, `held`, `lost`) and its Steam logon.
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

## Known limits and follow-ups

- The World Authority outbox settles about 4 commands per second at 220 ms, in order. Normal play
  (about 0.2 store trades per second on the live cluster) is far below that
  ([SE-2204](https://tasks.cometworks.se/tasks/SE-2204)).
- On a node that loses a race for a contract, Finish or Fail and their mod callbacks run locally
  before the World Authority refuses them; only the payments and the reputation change are skipped.
- `regionLink.rttMs` is cluster-wide. With a region host set up, main-host nodes also scale their
  cross-host timeouts by it, as in the acceptance runs.
  A per-node value is a follow-up ([SE-2274](https://tasks.cometworks.se/tasks/SE-2274)).
- Quasar's `regionNotice` fields come with its region follow-ups
  ([SE-2213](https://tasks.cometworks.se/tasks/SE-2213)); until then Quasar deployments use the
  defaults. Stopping Quasar.Host leaves region relays to the system's kill
  ([SE-2206](https://tasks.cometworks.se/tasks/SE-2206)).
- In a managed deployment, every region host should run a region relay. A region host without one
  gets no link-loss window, so a cut reassigns its units instead of holding them
  ([SE-2272](https://tasks.cometworks.se/tasks/SE-2272)).
- A refused join shows no reason on the client ([SE-2214](https://tasks.cometworks.se/tasks/SE-2214)).
- The acceptance runs used one machine with delay added (`tc netem`, or two network namespaces
  joined by a WireGuard tunnel with `CLUSTER_MR_TUNNEL=wg`) and two separate machines joined by a
  real WireGuard tunnel at 110 ± 10 ms each way. No run used a real Steam logon of a second relay.
  The Octahedron deployment, its rehearsal on a test cluster with a second host, and the real
  remote host are [SE-2218](https://tasks.cometworks.se/tasks/SE-2218).
