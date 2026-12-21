using System.Globalization;

namespace ClusterRegistry;

/// <summary>
/// T-0323/T-0397: the registry paces global save copies, the nodes do not. A node takes directives for as long as
/// <see cref="GatewayRegistry.ReplicaWork"/> hands one out; what bounds the cluster is the byte budget here
/// (<see cref="GlobalBytesPerSecond"/>). SE-2946: the partition save budgets and the replica queue alarm are gone with
/// the partition saves.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>A token bucket in bytes: full at first use, bursts up to <see cref="BurstSeconds"/> of its rate. The
    /// rate is passed in because the self-tests change it. A take may overdraw by one save, so a save larger than the
    /// burst still goes out (and the next waits for the debt).</summary>
    private struct ByteBudget
    {
        private const double BurstSeconds = 10;
        private double _tokens;
        private DateTimeOffset _refilled;
        private bool _started;

        public bool Available(int bytesPerSecond, DateTimeOffset now)
        {
            double capacity = bytesPerSecond * BurstSeconds;
            if (!_started)
            {
                _tokens = capacity;
                _started = true;
            }
            else if (now > _refilled)
                _tokens = Math.Min(
                    capacity,
                    _tokens + (now - _refilled).TotalSeconds * bytesPerSecond
                );
            _refilled = now;
            return _tokens > 0;
        }

        public void Spend(long bytes) => _tokens -= Math.Max(1, bytes);
    }

    /// <summary>T-0397: byte budget per second for ALL global save copies in the cluster
    /// (CLUSTER_REPLICA_GLOBAL_BYTES_PER_SECOND, default 1 MiB/s = about four 250 KB global saves a second, bursts up to
    /// 10 s). Paced because unpaced they were copied as fast as the nodes could fsync.</summary>
    internal static int GlobalBytesPerSecond = EnvInt(
        "CLUSTER_REPLICA_GLOBAL_BYTES_PER_SECOND",
        1 << 20
    );

    /// <summary>T-0397 (c), the fallback to store mode: how many of the NEWEST global saves must keep two usable node
    /// holders (CLUSTER_REPLICA_GLOBAL_NEWEST; 0 = all of them, today). Global saves were never retired before SE-1346 and a node holder
    /// counts only while its node lives, so with "all" the whole global history (~2,500 on w33) goes round the node
    /// rotation: every recycle re-copies what the retiring node held (~1,000-2,800 copies). With N > 0 only the newest N,
    /// the ones a snapshot names and the last clean shutdown's must; the others keep whatever holders they have and their
    /// files stay where they are (nothing is deleted).</summary>
    internal static int GlobalReplicaNewest = EnvInt("CLUSTER_REPLICA_GLOBAL_NEWEST", 0);
    private ByteBudget _globalBudget;
}
