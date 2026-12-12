# Upgrading the voxel journal

Use a complete, verified backup to rehearse the upgrade. Keep a copy of the original backup until the restore drill passes. Give the rehearsal its own registry, data folders, player ports and node identities. Disable external connections and automatic backups on the copy.

Before enabling voxel resets, verify that every node and World Authority can apply a reset from its box alone. The first run with the new ledger can requeue every recorded reset. A mixed cluster can lose terrain edits if a reader expects content and material arrays.

Record the base and tail of each storage before and after the rehearsal. Check that fresh nodes reach the same terrain hashes as the World Authority, including a regenerated asteroid and the edges of a reset. Measure the cold start, a restart with cached bases, and the time to save each planet during scheduled compaction.

Do not start a build that cannot read the retained journal. A small tail can still contain the only copy of a player's edit. Before rolling back, verify that every retained entry is readable by the target build or restore a compatible snapshot and account for changes since that snapshot.

## Compressed ranges

Each `.vjr` contains one checksummed entry. VJR3 keeps the VJR1 header through the voxel count. The two byte arrays that follow it form one raw DEFLATE stream. The final xxHash3 covers the header and the compressed bytes. A range that would grow stays VJR1. Reset markers stay VJR1 and cutouts and stubs stay VJR2.

The World Authority validates each checksum at startup and keeps the entry's identity, box and byte counts in memory. In `/voxel-journal-status`, `retainedBytes` counts the uncompressed payload and `retainedDiskBytes` counts the indexed files, including headers and checksums. A pending stub replacement counts at its new size.

A node sends `vjr=3` with its batch request to accept compressed ranges. The World Authority can then copy VJR3 entries into the reply and update the authority generation without expanding the payload. The 8 MiB batch limit still applies to the expanded entries, except for a single larger entry.

## Compaction

The daily sweep starts at 04:30 Europe/Stockholm by default. A storage also gets a new base once its applied journal reaches `voxel.compactBytes` (64 MiB on disk) or `voxel.compactEntries` (5,000 entries). Set either limit to zero to disable it. Emptying `voxel.compactAt` disables the daily sweep only.

If a node has yet to report its watermark, the World Authority retries the cut. Only edits after the blocked base count toward the next size trigger. A size run leaves the daily schedule alone.

`lastCompactionAgeSeconds` measures time since a full sweep persisted every selected base and read the replica watermarks. A slow replica can still block a cut. Check `compaction.retrying` and the `blockers` field in the log. The World Authority records the UTC completion time in `cluster/voxel/last-successful-compaction`. The age is null before the first recorded success.
