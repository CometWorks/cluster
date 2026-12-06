using System;

namespace ClusterPlugin;

/// <summary>
/// SE-2345: the numbering of a partition's saves. A SaveId (partition, generation, sequence) names one content for good:
/// the registry catalogues it idempotently and refuses the same id with other bytes. A node that gave a sequence back
/// after a save it had written (registration timed out, the answer lost; or refused) reused that id for its next capture,
/// overwrote the catalogued file and got "already registered differently" on every save until the stop, which then
/// blocked on the drain's Final. Pure rules, so the registry self-test runs them (section save-sequence-collision).
/// </summary>
internal static class SaveSequencePolicy
{
    /// <summary>The registry's exception type name in its 409 body for a SaveId catalogued with other content
    /// (GatewayRegistry.SaveContentConflictException). Any other save 409 is an ownership fence.</summary>
    internal const string ContentConflict = "SaveContentConflictException";

    public static bool IsContentConflict(string message) =>
        message != null && message.Contains(ContentConflict, StringComparison.Ordinal);

    /// <summary>
    /// The partition's sequence once the save that took <paramref name="taken"/> is done with. A number is given back only
    /// when nothing was written under it: a written file may be catalogued whatever the node heard back, so its number
    /// is spent. Only the newest number is given back, so a sequence another save reserved meanwhile is never handed out twice.
    /// </summary>
    public static uint AfterSave(uint current, uint taken, bool written) =>
        !written && current == taken ? current - 1 : current;

    /// <summary>After a content conflict: continue past the catalogue's newest sequence of the generation, never below
    /// what the node already used.</summary>
    public static uint Resync(uint current, long catalogued) =>
        Math.Max(current, checked((uint)Math.Max(0, catalogued)));

    /// <summary>
    /// How far the newest local save is ahead of the newest catalogued one, in seconds; 0 when nothing is written.
    /// A partition never catalogued is measured from its first written save.
    /// </summary>
    public static double CatalogueLagSeconds(
        DateTime newestWritten,
        DateTime newestCatalogued,
        DateTime firstWritten
    )
    {
        if (newestWritten == default)
            return 0;
        DateTime since = newestCatalogued != default ? newestCatalogued : firstWritten;
        return Math.Max(0, (newestWritten - since).TotalSeconds);
    }

    /// <summary>The self-check's verdict: more than three save intervals of local saves the registry does not have.</summary>
    public static bool CatalogueLags(double lagSeconds, int intervalSeconds) =>
        lagSeconds > 3.0 * intervalSeconds;
}
