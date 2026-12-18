using System;
using System.Text;
using ClusterProtocol;
using PluginSdk.Clustering;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// PluginSdk LocatePointAsync on the node: the Gateway's replies (whose JSON the ClusterRegistry plugin-services
    /// self-test covers) as placements, Online targeting its partition; a malformed reply is Unavailable, and Invalid,
    /// from a Gateway that predates "locate", is Unsupported.
    /// </summary>
    private static void PluginLocateWireRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("plugin-locate-wire: " + message);
        }
        PluginPointPlacement Reply(byte[] payload) =>
            PluginServices.LocatedPlacement(
                new PluginResult { Code = PluginResultCode.Success, Payload = payload }
            );
        var online = Reply(PluginLocateWire.Reply(PluginLocateWire.Coverage.Online, 42, "node-1"));
        Check(
            online
                is {
                    Code: PluginResultCode.Success,
                    Coverage: PluginPointCoverage.Online,
                    Partition: 42,
                    Node: "node-1",
                }
                && online.Target is { Kind: PluginTargetKind.Partition, Partition: 42 },
            "Online names the owner and targets the partition"
        );
        Check(
            Reply(PluginLocateWire.Reply(PluginLocateWire.Coverage.Offline, 44, null))
                is {
                    Code: PluginResultCode.Success,
                    Coverage: PluginPointCoverage.Offline,
                    Partition: 44,
                    Node: null,
                    Target: null,
                },
            "Offline names the partition only"
        );
        Check(
            Reply(PluginLocateWire.Reply(PluginLocateWire.Coverage.None, 0, null))
                is {
                    Code: PluginResultCode.Success,
                    Coverage: PluginPointCoverage.None,
                    Target: null
                },
            "None"
        );
        Check(
            Reply(Encoding.UTF8.GetBytes("garbage"))
                is { Code: PluginResultCode.Unavailable, Coverage: PluginPointCoverage.Unknown },
            "a malformed reply is Unavailable"
        );
        foreach (
            var (code, expected) in new[]
            {
                (PluginResultCode.Invalid, PluginResultCode.Unsupported),
                (PluginResultCode.Capacity, PluginResultCode.Capacity),
                (PluginResultCode.Unavailable, PluginResultCode.Unavailable),
                (PluginResultCode.Fenced, PluginResultCode.Fenced),
            }
        )
            Check(
                PluginServices.LocatedPlacement(PluginResult.Failure(code))
                    is { Coverage: PluginPointCoverage.Unknown } failure
                    && failure.Code == expected,
                code + " answers " + expected
            );
    }
}
