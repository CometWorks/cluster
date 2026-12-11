using System;

namespace ClusterPlugin;

/// <summary>
/// SE-2123, SE-2393: when the World Authority reports a storage's voxel journal watermark to the Registry, and what it
/// does when the report fails.
/// </summary>
internal static class VoxelCatalogReportPolicy
{
    /// <summary>The longest wait between two tries of a report that failed in transport or with a server error.</summary>
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A watermark is reported once the World Authority applied its catalogued base and everything its own journal
    /// retains. Before that a starting World Authority reported a tail below the base (400) or below the Registry's
    /// row (409), thousands of times while its journal replay ran.
    /// </summary>
    internal static bool Ready(long applied, long baseTail, long retained) =>
        applied >= baseTail && applied >= retained;

    /// <summary>
    /// Only a transport error (no status), a timeout, a throttle or a server error is tried again. A refusal (400,
    /// 409) answers the same until the watermark changes, so it is logged once and dropped.
    /// </summary>
    internal static bool Retries(int? status) => status is null or 408 or 429 or >= 500;

    /// <summary>Doubling from 250 ms after each failure in a row, at most <see cref="MaxBackoff"/>.</summary>
    internal static TimeSpan Backoff(int failures) =>
        TimeSpan.FromMilliseconds(
            Math.Min(
                MaxBackoff.TotalMilliseconds,
                250 * Math.Pow(2, Math.Clamp(failures - 1, 0, 16))
            )
        );
}
