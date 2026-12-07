using System.Threading;
using System.Threading.Tasks;
using ClusterProtocol;
using PluginSdk.Clustering;
using VRageMath;

namespace ClusterPlugin;

internal sealed partial class PluginServices : IPluginClusterLocateProvider
{
    /// <summary>The partition covering a sphere, from the gateway's "locate" (partitionAt=v1), which budgets per
    /// plugin. The plugin and the sphere are checked here as the Gateway checks them, so an Invalid from the Gateway is
    /// one from before "locate".</summary>
    public async Task<PluginPointPlacement> LocatePointAsync(
        string plugin,
        Vector3D position,
        double radius,
        CancellationToken cancellationToken
    ) =>
        !PluginRecordStore.ValidName(plugin)
        || !PluginLocateWire.Valid(position.X, position.Y, position.Z, radius)
            ? PluginPointPlacement.Failure(PluginResultCode.Invalid)
            : LocatedPlacement(
                await ExecuteAsync(
                        new PluginRequest
                        {
                            Action = "locate",
                            Plugin = plugin,
                            Payload = PluginLocateWire.Request(
                                position.X,
                                position.Y,
                                position.Z,
                                radius
                            ),
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );

    /// <summary>The "locate" reply as a placement; a malformed one is Unavailable, and an Invalid is Unsupported.</summary>
    internal static PluginPointPlacement LocatedPlacement(PluginResult result) =>
        result.Code != PluginResultCode.Success
            ? PluginPointPlacement.Failure(
                result.Code == PluginResultCode.Invalid ? PluginResultCode.Unsupported : result.Code
            )
        : PluginLocateWire.ReadReply(result.Payload) is var (coverage, partition, node)
            ? new PluginPointPlacement
            {
                Code = PluginResultCode.Success,
                Coverage = coverage switch
                {
                    PluginLocateWire.Coverage.Online => PluginPointCoverage.Online,
                    PluginLocateWire.Coverage.Offline => PluginPointCoverage.Offline,
                    PluginLocateWire.Coverage.None => PluginPointCoverage.None,
                    _ => PluginPointCoverage.Unknown,
                },
                Partition = partition,
                Node = node,
            }
        : PluginPointPlacement.Failure(PluginResultCode.Unavailable);
}
