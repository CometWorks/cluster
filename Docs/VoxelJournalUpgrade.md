# Upgrading the voxel journal

Use a complete, verified backup to rehearse the upgrade. Keep a copy of the original backup until the restore drill passes. Give the rehearsal its own registry, data folders, player ports and node identities. Disable external connections and automatic backups on the copy.

Before enabling voxel resets, verify that every node and World Authority can apply a reset from its box alone. The first run with the new ledger can requeue every recorded reset. A mixed cluster can lose terrain edits if a reader expects content and material arrays.

Record the base and tail of each storage before and after the rehearsal. Check that fresh nodes reach the same terrain hashes as the World Authority, including a regenerated asteroid and the edges of a reset. Measure the cold start, a restart with cached bases, and the time to save each planet during scheduled compaction.

Do not start a build that cannot read the retained journal. A small tail can still contain the only copy of a player's edit. Before rolling back, verify that every retained entry is readable by the target build or restore a compatible snapshot and account for changes since that snapshot.

## Compressed ranges

Each `.vjr` contains one checksummed entry. VJR3 keeps the VJR1 header through the voxel count. The two byte arrays that follow it form one raw DEFLATE stream. The final xxHash3 covers the header and the compressed bytes. A range that would grow stays VJR1. Reset markers stay VJR1 and cutouts and stubs stay VJR2.

The World Authority validates each checksum at startup and keeps the entry's identity, box and byte counts in memory. In `/voxel-journal-status`, `retainedBytes` counts the uncompressed payload and `retainedDiskBytes` counts the indexed files, including headers and checksums. A pending stub replacement counts at its new size.

A node sends `vjr=3` with its batch request to accept compressed ranges. The World Authority can then copy VJR3 entries into the reply and update the authority generation without expanding the payload. The 8 MiB batch limit still applies to the expanded entries, except for a single larger entry.

## Preparing a rollback copy

Stop the rehearsal cluster and use the World Authority's `cluster/voxel` directory from a consistent backup. Keep the matching registry, world data and all node data from the same backup. On Linux with Python 3.11 or later and `libxxhash.so.0`, choose a new destination outside the source tree. Allow room for the entire directory with every range expanded.

```sh
python3 Test/tools/voxel_journal_inflate.py backup/cluster/voxel rollback/cluster/voxel
```

Create the destination's parent directory first. The tool copies bases, the operation log and other files, preserves edit timestamps and validates every retained journal entry. It inflates VJR3 to VJR1, recomputes xxHash3 and rereads the output to verify the bytes and both voxel channels. It publishes the directory only after all entries pass. Existing VJR1 ranges, full reset payloads and VJR2 entries stay byte-for-byte identical.

A reset marker has no channel data for a legacy reader. The tool refuses any retained marker, unknown format, invalid entry or symlink. If a marker blocks rollback, set `voxelReset.enabled` to `false` first: while it is on, the World Authority keeps adding markers every `voxelReset.scanSeconds`, and a marker written after the compaction blocks the next backup too. Wait one scan, compact through the markers with the current build after replicas catch up, and check that `voxel_journal_audit.py` counts no resets in the retained journal. Then stop the cluster and take another consistent backup. Never discard an entry to make the check pass.

Check that the target build supports VJR2 cutouts and superseded stubs, full resets, the ledger and the rest of the backup. The tool only converts retained World Authority journal files. Rehearse a restart of the target build with the copy and compare storage tails and terrain hashes before switching versions.

## Compaction

The daily sweep starts at 04:30 Europe/Stockholm by default. A storage also gets a new base once its applied journal reaches `voxel.compactBytes` (64 MiB on disk) or `voxel.compactEntries` (5,000 entries). Set either limit to zero to disable it. Emptying `voxel.compactAt` disables the daily sweep only.

If a node has yet to report its watermark, the World Authority retries the cut. Only edits after the blocked base count toward the next size trigger. A size run leaves the daily schedule alone.

`lastCompactionAgeSeconds` measures time since a full sweep persisted every selected base and read the replica watermarks. A slow replica can still block a cut. Check `compaction.retrying` and the `blockers` field in the log. The World Authority records the UTC completion time in `cluster/voxel/last-successful-compaction`. The age is null before the first recorded success.
