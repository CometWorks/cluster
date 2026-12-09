using System;

namespace ClusterPlugin;

/// <summary>
/// SE-2338: what an owner does with a refused offline offer. The Registry names OfflineOwnerLostException in its 409
/// when it no longer records the offering node as the owner at the offer's generation: the offer was committed and
/// its answer lost, and the partition has since been loaded elsewhere, taken offline again or released. The frozen
/// members are then a stale copy and close, as the lost-ownership purge closes one. Any other refusal comes while
/// the node still owns the partition, so it thaws and stays online.
/// </summary>
internal static class OfflineRefusal
{
    /// <summary>The registry's exception type name in its 409 body (GatewayRegistry.OfflineOwnerLostException).</summary>
    internal const string OwnerLost = "OfflineOwnerLostException";

    public static bool Closes(string message) =>
        message != null && message.Contains(OwnerLost, StringComparison.Ordinal);
}
