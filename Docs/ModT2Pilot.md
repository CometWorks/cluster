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

## What the probes cannot see

51 mods that the scan rated D (needs adaptation) came out SAME. Every one of them has
scan hits in several breakage classes of the clustering plan (`Plan/Modding.md` 4.3): B1
in 36, B2 35, B3 32, B4 32, B5 29, B6 23, B7 35, B8 29. The pilot's probes compared load,
definitions, logs, the entity census, mod channel sets and probe grid state, which catch
none of these classes directly. Since [SE-1846](https://tasks.cometworks.se/tasks/SE-1846)
the probe records the cheapest generic signal per class, reported as soft probes in the
`soft` column (with their details at the end of `detail`) and kept out of the result until
the full run calibrates them against the scan:

| Class | Soft probe | What it compares | Blind spot |
|---|---|---|---|
| B1 world scans | `scan~` | entities returned per ModAPI scan (`GetEntities`, sphere and box queries), best role against standalone | scans that run only for a player or a trigger |
| B2 registries | `registry~` | collection sizes in mod session component fields, per role | static caches: reading a static field runs the type's static constructor, so they are left alone |
| B3 dereference | `lookup~` | share of ModAPI `GetEntityById`/`TryGetEntityById` calls that miss | ids stored as integers and resolved later |
| B4 logic state | `logic~`, `logic-handover~` | instance fields of the mod's game logic components on probe blocks: simple values, collection sizes, null or set | blocks the probe does not spawn; values changing within 10 s are dropped as volatile |
| B5 broadcast | none | needs clients on two nodes; `traffic~` shows only a sender that stops | everything |
| B6 duplicates | `traffic~` | mod messages, chat lines and notifications per frame, summed over the roles against standalone | timers longer than the run |
| B7 KV and files | `storage~` | world storage files and ModAPI variable names per role | writes made only at save |
| B8 per player | none | needs a client switch, covered once for all mods by [SE-1882](https://tasks.cometworks.se/tasks/SE-1882) | everything |

The send counts the pilot already recorded are enough to check the B6 probe offline:
rescoring the 86 clean pilot runs leaves every SAME/DIFF result as it was and flags
`traffic~` on 3 of the 51 D-but-SAME mods (Nanite Control Facility, Whip's Railgun Weapon
Framework, Sleep Mod: Sleep Mod's broadcast ran 49 times on standalone and 77, 63 and 64
times on the three cluster roles) and on 2 U mods. The other soft probes need the new probe
build. The pilot's `load` probe also never compared mod session components: the list was
filtered by a table that holds only entity component types, so it was always empty. Fixed.

## Full run

[SE-1846](https://tasks.cometworks.se/tasks/SE-1846) runs
[ModCorpus/t2-queue.tsv](ModCorpus/t2-queue.tsv), 392 mods in this order: the 14 pilot
mods that failed on the hub fetch, the 324 scripted ranked mods the pilot did not run, and
every 20th ranked data-only mod (54, the plan's 5% sample, spread over the ranking). Each
part is by subscription rank. [ModCorpus/t2-queue-catalogue.tsv](ModCorpus/t2-queue-catalogue.tsv)
lists the corpus items it needs, dependencies included: 502 items, 389 of them not yet in the
pilot corpus, 36.5 GB by catalogue size (up to about 91 GB on disk).

The 14 pilot ERRORs were Magnetar starts without hub data: every run started from an empty
config, each start asked GitHub for the hub's commit, and from 03:15 CET the anonymous
allowance of 60 requests an hour (shared by both hosts) was gone. Magnetar then had no
error-reporting plugin and stopped. Now only the baseline run fetches the hub; the runner
pins what it got and seeds every later server from it, so a mod run makes no GitHub request.

At the pilot's pace (155 s of worker time per mod, six workers) the run takes about 17
worker hours and about 3.3 hours of wall clock with the pilot's split (four workers and
two-thirds of the queue on one host, two workers and a third on the other), and under 1 GB
of results; run roots are deleted after each mod.

### Root-causing a DIFF

Three switches for reruns of single mods (`--only ID`), none of them for a full run:

- `MOD_T2_KEEP_RUN_ROOT=1` keeps the run root in `T2-<id>/run-root`, without the staged mods
  and Magnetar folders: the worlds, the node data and the handover gate's diff dumps
  (`node-2-data/cluster/handover-diff`).
- `MOD_T2_ROUNDTRIP=1` reloads the probe grids on standalone: they are saved, closed, created
  again from those builders and serialized at once and after the next updates.
  `mod_t2_roundtrip.py T2-<id> [FIELD...]` prints what changed. A handover gate residual
  that a standalone reload shows too is a load-time change, not a transfer loss.
- `MOD_T2_PLACEMENT=FILE` stages an admin placement file (`<id> everywhere`, see
  [ModCompat.md](ModCompat.md)) for every role, to test whether the automatic placement causes
  a DIFF.

Three probe rules came out of the SE-1846 root-cause pass. The WA has no grids, so it is
checked only for the mod message handlers standalone had at load, not for those that block
logic registers later. Entities a mod creates with `Save` off are counted as `<type>~local`
and left out of the cross-role sum, since every process makes its own. And a failed world
storage read (`FileNotFoundException` or `IOException` from the storage wrapper) counts as
the same error whichever of the two a run gets: a mod that writes its default config on
another thread and reads it back at once gets either, by timing, on any server.

## Cost

| Tier | Per mod | 100 mods |
|---|---|---|
| T1 load smoke ([SE-1844](https://tasks.cometworks.se/tasks/SE-1844)) | 36 to 49 s cluster time (batched worlds) | 1 to 1.5 cluster hours |
| T2 generic (this pilot) | median 158 s on the faster host, 176 s on the slower; standalone 64 to 70 s, cluster 93 to 106 s | 3.7 worker hours for the 86 clean runs; 36 min wall clock with six workers |
| T3 mod-specific (the eight existing tests) | 4 to 6 runs of 75 to 240 s | 10 to 20 min host time, plus about one agent session to write |

A worker peaks at four game processes, about 13 GB. T1 and T2 need no inference per mod;
the full cost report with the T3 budget options is on
[SE-1845](https://tasks.cometworks.se/tasks/SE-1845).
