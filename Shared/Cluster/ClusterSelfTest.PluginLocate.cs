using System;
using System.Text;
using PluginSdk.Clustering;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// PluginSdk LocatePointAsync on the node: the request's sphere as the Gateway reads it, the Gateway's replies
    /// (ClusterRegistry plugin-services self-test) as placements, and every other answer as no answer: a malformed or
    /// Unknown coverage is Unavailable, and Invalid, from a Gateway that predates "locate", is Unsupported.
    /// </summary>
    private static void PluginLocateWireRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("plugin-locate-wire: " + message);
        }
        string payload = Encoding.UTF8.GetString(
            PluginLocateWire.Payload(new Vector3D(1.5, -2_000_000, 3), 25)
        );
        Check(
            payload == "{\"X\":1.5,\"Y\":-2000000,\"Z\":3,\"Radius\":25}",
            "request payload " + payload
        );

        PluginPointPlacement Reply(string json) =>
            PluginLocateWire.Reply(
                new PluginResult
                {
                    Code = PluginResultCode.Success,
                    Payload = Encoding.UTF8.GetBytes(json),
                }
            );
        var online = Reply("{\"Coverage\":\"Online\",\"Partition\":42,\"Node\":\"node-1\"}");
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
            Reply("{\"Coverage\":\"Offline\",\"Partition\":44,\"Node\":null}")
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
            Reply("{\"Coverage\":\"None\",\"Partition\":0,\"Node\":null}")
                is {
                    Code: PluginResultCode.Success,
                    Coverage: PluginPointCoverage.None,
                    Partition: 0,
                    Target: null,
                },
            "None"
        );
        foreach (
            string malformed in new[]
            {
                "{\"Coverage\":\"Unknown\",\"Partition\":0,\"Node\":null}",
                "{\"Coverage\":\"7\",\"Partition\":0,\"Node\":null}",
                "{\"Coverage\":\"1\",\"Partition\":0,\"Node\":null}",
                "{\"Coverage\":\"Online, None\",\"Partition\":0,\"Node\":null}",
                "{\"Coverage\":\"Online\"}",
                "{\"Coverage\":\"Online\",\"Partition\":42,\"Node\":null}",
                "{\"Coverage\":\"Online\",\"Partition\":0,\"Node\":\"node-1\"}",
                "{\"Coverage\":\"Offline\",\"Partition\":44,\"Node\":\"node-1\"}",
                "{\"Coverage\":\"None\",\"Partition\":7,\"Node\":null}",
                "garbage",
                "",
            }
        )
            Check(
                Reply(malformed)
                    is {
                        Code: PluginResultCode.Unavailable,
                        Coverage: PluginPointCoverage.Unknown
                    },
                "a malformed reply is Unavailable: " + malformed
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
                PluginLocateWire.Reply(PluginResult.Failure(code))
                    is { Coverage: PluginPointCoverage.Unknown } failure
                    && failure.Code == expected,
                code + " answers " + expected
            );
    }
}
