using System;
using System.Text.Json;
using PluginSdk.Clustering;
using VRageMath;

namespace ClusterPlugin;

/// <summary>PluginSdk LocatePointAsync's Gateway operation "locate" (PluginServices.LocatePointAsync), as plain data.</summary>
internal static class PluginLocateWire
{
    /// <summary>The "locate" request's sphere, JSON {X, Y, Z, Radius}: Vector3D has fields, which System.Text.Json
    /// skips.</summary>
    internal static byte[] Payload(Vector3D position, double radius) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                position.X,
                position.Y,
                position.Z,
                Radius = radius,
            }
        );

    /// <summary>The "locate" reply as a placement: JSON {Coverage, Partition, Node}, Coverage by exact name. Other codes
    /// pass through, except Invalid: the node always sends a valid plugin id and sphere, so it is a Gateway from
    /// before "locate", which does not know the operation.</summary>
    internal static PluginPointPlacement Reply(PluginResult result)
    {
        if (result.Code != PluginResultCode.Success)
            return PluginPointPlacement.Failure(
                result.Code == PluginResultCode.Invalid ? PluginResultCode.Unsupported : result.Code
            );
        try
        {
            using var reply = JsonDocument.Parse(result.Payload ?? Array.Empty<byte>());
            var root = reply.RootElement;
            var coverage = root.GetProperty("Coverage").GetString() switch
            {
                "Online" => PluginPointCoverage.Online,
                "Offline" => PluginPointCoverage.Offline,
                "None" => PluginPointCoverage.None,
                _ => PluginPointCoverage.Unknown,
            };
            ulong partition = root.GetProperty("Partition").GetUInt64();
            string node = root.GetProperty("Node").GetString();
            // Online must name the partition and its owner, or Target would route nowhere.
            if (
                coverage != PluginPointCoverage.Unknown
                && (coverage != PluginPointCoverage.Online || partition != 0 && node != null)
            )
                return new PluginPointPlacement
                {
                    Code = PluginResultCode.Success,
                    Coverage = coverage,
                    Partition = partition,
                    Node = node,
                };
        }
        catch
        { /* A malformed reply is no answer. */
        }
        return PluginPointPlacement.Failure(PluginResultCode.Unavailable);
    }
}
