# Research (progression)

When research is on, a player can weld a block only once they have researched it. Space Engineers keeps this research
per identity, in each server's research session component, and the welder checks the client's own copy before it
welds a block or a projected one.

In a cluster, every regular node used to keep its own research and never told the others. A node that was rotated away
took its research with it. Players found blocks locked again and could not weld them.

`ResearchAuthority` keeps research on the World Authority:

- **Reporting changes:** a regular node reports every unlock to the World Authority, as an `add` request on the
  `research` subsystem. This covers welding a block, faction sharing and admin unlocks. It also reports admin resets and
  locks (`reset`, `lock`, `resetall`).
- **Publishing:** the World Authority applies the change to its own research, which it saves with its world. Whenever
  the research changes, it publishes all of it, at most every 2 s.
- **Merging on nodes:** a node merges the published research into its own. It adds what is missing through vanilla
  `UnlockResearchDirect`, so its clients learn about it without a notification. It drops what the World Authority no
  longer has.
- **Unconfirmed unlocks:** an unlock the World Authority has not confirmed is kept, and sent again every 10 s.
  Research a node held before it first heard from the World Authority is sent as well.

A dropped unlock reaches a node's clients only when they rejoin, because vanilla has no event that takes research away
from a client.
