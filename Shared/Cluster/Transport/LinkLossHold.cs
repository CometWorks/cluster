namespace ClusterPlugin;

/// <summary>
/// SE-2364: the holds of a lost region link count on one clock with the Registry's link-loss window. A cut within
/// <see cref="Quiet"/> of the return from a window continues that window, so the region relay, the Gateway's hold of
/// its sessions and a node's hold of its clients continue their earlier hold the same way. A fresh hold would keep
/// the region's players on nodes the continued window has already declared Dead.
/// </summary>
internal static class LinkLossHold
{
    /// <summary>Plan/MultiRegion.md §11: balancing resumes after this much quiet since a return; a cut inside it continues the window.</summary>
    public static readonly System.TimeSpan Quiet = System.TimeSpan.FromSeconds(30);

    /// <summary>
    /// Where a hold that starts at <paramref name="now"/> counts from: the start of the earlier hold
    /// (<paramref name="heldSince"/>) when it ended in a return at <paramref name="backAt"/> less than
    /// <see cref="Quiet"/> ago, otherwise <paramref name="now"/>. All in ticks; 0 means none.
    /// </summary>
    public static long Start(long now, long backAt, long heldSince) =>
        backAt != 0 && heldSince != 0 && now - backAt < Quiet.Ticks ? heldSince : now;
}
