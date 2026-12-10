# Economy stations

Space Engineers places a world's NPC trade stations once, when it creates the NPC factions. It places outposts and
orbital stations only around the planets that exist at that moment. A world whose planets were added later has
deep-space stations only. They are scattered through `StationsDistanceInnerRadius`, often 1,000 km or more from any
planet. A station is built only when something comes within 15 km of it, so no station is ever built, and neither the
station advert screens nor the tutorial's station GPS have anything to show.

## Placing the stations again

`economy.regenerateStations` is a run number, 0 by default. When it is above the run that the World Authority's world
records in `cluster-economy-stations.txt` (in the save folder), the World Authority does the following once its session
is ready:

1. It removes every station of every faction. It refuses, and logs why, if any station has been built, if no planet is
   loaded, or if economy is off.
2. It runs the game's own station placement with the planets loaded now.
3. It forces an economy tick, which stocks the new stations.
4. It records the run number.

The faction snapshot carries the new stations to every node. Look for this log line on the World Authority:

```
[ClusterPlugin] economy stations regenerate done=true run=1 planets=5 removed=66 placed=Outpost=..,OrbitalStation=..,SpaceStation=..
```

Once the World Authority has saved, restart the regular nodes. A node keeps the station cells it has already
generated until it restarts.

To place the stations again later, set a higher number.

## Built stations in a cluster

A station is built by the regular node whose player comes near it, and the game records the grid in that node's
faction state only. The node now reports each station it built to the World Authority (`economy-stations` request).
The World Authority records the first report for each station, and its snapshot then tells every node the station
exists. Until that snapshot arrives, the node keeps the grid it built.

The economy tick, which refills a station's reactors and tanks, runs on the World Authority, which holds no grids. A
regular node now refills the stations whose grids it holds, every `EconomyTickInSeconds`.
