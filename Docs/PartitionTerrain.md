# Partition terrain experiment

[SE-2737](https://tasks.cometworks.se/tasks/SE-2737) asks whether a mining partition can keep its own terrain edits. A ship that leaves a mine must leave the tunnel behind. A node taking over the ship must see the tunnel before it runs physics.

Use disposable worlds only. The experiment depends on the test plugin and uses one simulation owner for the entire contact area. The ordinary cluster still uses the World Authority journal. Do not mix the two formats or point the experiment at a deployed world.

## Acceptance criteria

Require identical content, material and collision after a cold return. Both holders must persist the same group before the writer acknowledges it. A missing block, conflicting prefix or stale grant must stop recovery. Reject a write fence that allows a drill to pay out ore for a canceled cut.

Compare against the same source tree with the journal enabled. Investigate terrain pauses above 50 ms. A repeatable pause over 100 ms or a regression over 10% in p99 frame, freeze or wake time calls for revision. Keep 10 GiB of RAM free on each test host. Compare timings only for equivalent completed work and durability.
