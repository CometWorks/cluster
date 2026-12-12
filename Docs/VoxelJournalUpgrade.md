# Upgrading the voxel journal

Use a complete, verified backup to rehearse the upgrade. Keep a copy of the original backup until the restore drill passes. Give the rehearsal its own registry, data folders, player ports and node identities. Disable external connections and automatic backups on the copy.

Before enabling voxel resets, verify that every node and World Authority can apply a reset from its box alone. The first run with the new ledger can requeue every recorded reset. A mixed cluster can lose terrain edits if a reader expects content and material arrays.

Record the base and tail of each storage before and after the rehearsal. Check that fresh nodes reach the same terrain hashes as the World Authority, including a regenerated asteroid and the edges of a reset. Measure the cold start, a restart with cached bases, and the time to save each planet during scheduled compaction.

Do not start a build that cannot read the retained journal. A small tail can still contain the only copy of a player's edit. Before rolling back, verify that every retained entry is readable by the target build or restore a compatible snapshot and account for changes since that snapshot.
