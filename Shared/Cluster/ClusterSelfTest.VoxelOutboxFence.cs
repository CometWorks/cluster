using System;
using System.IO;
using System.Linq;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2445: the voxel outbox names the epoch that wrote each entry, across a restart on the same data root, so the
    /// World Authority can refuse a Dead epoch's; entries a 0.3.5x node left have none and are sent as before. A
    /// fence drops what the outbox holds and adds nothing more, and a restart finds it empty. Before the fix the
    /// fence left the voxel outbox alone and the next start sent it.
    /// </summary>
    private static void VoxelOutboxFence()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("voxel-outbox-fence: " + message);
        }
        string directory = Path.Combine(
            Path.GetTempPath(),
            "voxel-outbox-fence-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            // A 0.3.5x node left one entry: no epochs file.
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, 1L.ToString("D20") + ".vjr"), [1]);
            var outbox = new VoxelOutbox(directory);
            outbox.Add([2], 5);
            outbox.Add([3], 5);
            outbox = new VoxelOutbox(directory); // a restart as epoch 6
            outbox.Add([4], 6);
            string pending = string.Join(
                ",",
                outbox.Pending().Select(x => x.Envelope[0] + "@" + x.Epoch)
            );
            Check(pending == "1@0,2@5,3@5,4@6", "entries and their epochs: " + pending);
            outbox.Acknowledge(outbox.Pending().First().Id);
            Check(outbox.Pending().First().Epoch == 5, "acknowledging keeps the epochs");
            int dropped = outbox.Fence();
            Check(dropped == 3 && outbox.Count == 0, $"the fence drops the outbox: {dropped}");
            Check(outbox.Add([5], 6) == 0 && outbox.Count == 0, "a fenced outbox adds nothing");
            Check(
                new VoxelOutbox(directory).Pending().Count() == 0,
                "a restart on the data root finds nothing to send"
            );
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }
}
