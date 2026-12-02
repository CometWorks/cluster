# Generic T2 pilot on the top 100 scripted mods

Tier T2 of the [mod compatibility plan](ModCompat.md) runs every mod on a standalone
server and on a cluster and compares the two with no mod-specific code. The runner is
[`Test/mod_t2_pilot.py`](../Test/mod_t2_pilot.py) with the
[`ModDiffProbe`](../Test/ModDiffProbe/Plugin.cs) test plugin; the
[Test README](../Test/README.md#generic-t2-pilot) has the commands. The pilot covered the
100 highest ranked mods that have scripts in the [verdict table](ModCorpus/verdicts.tsv)
(ranks 1 to 244), with their Workshop dependencies. Results are in
[ModCorpus/t2-pilot.tsv](ModCorpus/t2-pilot.tsv).

## What is compared

Each mod loads on a standalone server, then on the World Authority and two regular
nodes. One unmodded run per results folder is the baseline: whatever already differs
between standalone and cluster without mods (the cluster's own mod channel handler,
its definition changes, its log exceptions) is subtracted.

| Probe | Observation | Compared |
|---|---|---|
| load | Scripts compiled per mod, mod session components, definition errors | each role against standalone |
| defs | SHA-256 of every definition's object builder, data folder path removed | each role against standalone |
| errors | Exception type and first stack frame from the logs, minus the baseline | each role against standalone |
| entities | Entity census by type and block count after a 20 s settle, minus the baseline | standalone against the sum of all roles |
| messages | Mod message handlers registered; channels sent on | handlers per role, channels standalone against all roles |
| spawn | Probe grids (below) spawned and their state | node-1 against standalone |
| handover | Probe grid state after a forced handover of their partition | node-2 after against node-1 before |
| crash | A cluster process exited | |

Probe grids are static single-block grids built from the mod's blocks that have mod
game logic, vanilla blocks the mod attaches logic to, the mod's other blocks, then a
fixed vanilla set (battery, cargo container, thruster, remote control), 16 at most.
Their state is every terminal property value, custom data, the game logic component
types, the entity mod storage of grid and blocks, and integrity. Values that change
between two samples 10 s apart on either side are left out. Mod storage is compared by
key and length; its content hash is reported in the `soft` column only, because records
such as MES's carry write timestamps and entity ids that differ between any two servers.

A mod is SAME when no probe differs, DIFF with the probes that differed, and ERROR when
standalone could not load it or the harness failed.

Not covered: the client node switch (B8) and anything that needs a player. A headless
client per mod would add a client start of about two minutes and 4 GB of RAM to a run
that takes three minutes, and most of what it would see (client-side mod instances
across a switch) is covered once for all mods by
[SE-1882](https://tasks.cometworks.se/tasks/SE-1882). Mods that act only on players,
on timers longer than the settle time, or on blocks a player builds show as SAME here.

## Results

Run on 2026-12-02 on two Linux test hosts (four workers on one, two on the other), DS
01.211.019 build, Magnetar 2.4.3.9, cluster 0.3.37 built from this branch. The table has
one row per mod: the 100 ranked mods plus 9 rank-0 dependency rows that the first pass
picked up by mistake (all 9 SAME, kept as extra coverage).

| Top 100 | Mods |
|---|---|
| SAME | 71 |
| DIFF | 15 |
| ERROR | 14 |

- **handover, 13 mods.** The forced handover of the probe grids failed: the target refused
  the import because the frozen source and the imported object builders differed
  (`HandoverImportException ... residuals=7..14`). Eight are WeaponCore (3154371364) and seven
  weapon packs on it; the others are Ladder, Plane Parts, Ship Parachutes, NPC Defense Shields
  Provider and Daily Needs Survival Kit. Filed as
  [SE-2180](https://tasks.cometworks.se/tasks/SE-2180).
- **spawn, 1 mod.** Projector Preview (517675282) adds a mod storage entry to a block on
  standalone but not on node-1.
- **entities, 1 mod.** Rich HUD Master (1965654081): one proxy antenna fewer on the cluster
  than the baseline predicts; likely noise, to check in SE-1846.
- **ERROR, 14 mods.** Not the mods: from 03:15 CET every Magnetar start failed its GitHub hub
  fetch with HTTP 403 (anonymous rate limit, 60 requests an hour, shared by both hosts) and
  wrote a broken sources config. 35 runs failed this way; 21 were rerun clean, 14 are left
  for SE-1846. The runner tags these rows `infra`. Before a 1,500-mod run, the hub fetch must
  be skipped or authenticated.

Four mods ran on both hosts and agreed (SAME each time). MES is SAME: its NPC record survives
the handover (the SE-1912 fix is on this branch); the record's content hash differs, as it
carries write times, which shows only in the `soft` column.

### Against the scan verdicts

| Scan | SAME | DIFF | ERROR |
|---|---|---|---|
| B | 5 | 1 | 2 |
| C | 0 | 0 | 1 |
| D | 51 | 7 | 10 |
| U | 15 | 7 | 1 |

Disagreements:

- B but DIFF: NPC Defense Shields Provider (2043339470, rank 130), handover import refused.
  The scan found no flagged member; the problem is in what the cluster freezes, not in a
  ModAPI call.
- D but SAME: 51 mods. The scan flags members (world scans, client messaging, physics
  queries) that need a player, a client or a specific trigger, which generic server probes do
  not exercise. SAME here does not clear them; it says the load, definitions, entities, mod
  channels and a mod block's state survive. These are the candidates for T3.
- U: 15 SAME and 7 DIFF (all handover refusals), so T2 gives a first live
  answer for mods the scan could not classify.

## Cost

| Tier | Per mod | 100 mods |
|---|---|---|
| T1 load smoke ([SE-1844](https://tasks.cometworks.se/tasks/SE-1844)) | 36 to 49 s cluster time (batched worlds) | 1 to 1.5 cluster hours |
| T2 generic (this pilot) | median 158 s on the faster host, 176 s on the slower; standalone 64 to 70 s, cluster 93 to 106 s | 3.7 worker hours for the 86 clean runs; 36 min wall clock with six workers |
| T3 mod-specific (the eight existing tests) | 4 to 6 runs of 75 to 240 s | 10 to 20 min host time, plus about one agent session to write |

A worker peaks at four game processes, about 13 GB. T1 and T2 need no inference per mod;
the full cost report with the T3 budget options is on
[SE-1845](https://tasks.cometworks.se/tasks/SE-1845).
