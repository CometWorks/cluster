#nullable enable
using System;
using System.Text.Json;

namespace ClusterProtocol;

/// <summary>
/// PluginSdk LocatePointAsync's Gateway operation "locate" as plain data, shared by the node that asks and the Gateway
/// that answers. The request is JSON {X, Y, Z, Radius}, the reply {Coverage, Partition, Node}: "Online" names the
/// partition and its owner, "Offline" the partition only, "None" neither (PluginSdk PluginPointCoverage by name).
/// </summary>
internal static class PluginLocateWire
{
    /// <summary>The largest coordinate or radius, in metres, also the partitionAt=v1 query's (PartitionAt.MaxCoordinate):
    /// far beyond any world, far below a squared overflow.</summary>
    internal const double MaxCoordinate = 1e12;

    private sealed record Sphere(double? X, double? Y, double? Z, double? Radius);

    private sealed record Placement(string? Coverage, ulong? Partition, string? Node);

    /// <summary>A finite centre and a radius of 0 or more, none beyond <see cref="MaxCoordinate"/>.</summary>
    internal static bool Valid(double x, double y, double z, double radius) =>
        Math.Abs(x) <= MaxCoordinate
        && Math.Abs(y) <= MaxCoordinate
        && Math.Abs(z) <= MaxCoordinate
        && radius >= 0
        && radius <= MaxCoordinate;

    internal static byte[] Request(double x, double y, double z, double radius) =>
        JsonSerializer.SerializeToUtf8Bytes(new Sphere(x, y, z, radius));

    /// <summary>The request's sphere, or null when it is malformed or not <see cref="Valid"/>.</summary>
    internal static (double X, double Y, double Z, double Radius)? ReadRequest(byte[]? payload) =>
        Read<Sphere>(payload) is { X: double x, Y: double y, Z: double z, Radius: double radius }
        && Valid(x, y, z, radius)
            ? (x, y, z, radius)
            : null;

    /// <summary>The answer, named on the wire as PluginSdk's PluginPointCoverage.</summary>
    internal enum Coverage
    {
        None,
        Online,
        Offline,
    }

    /// <summary>The reply: the partition 0 for None, the node the owner's for Online only (ReadReply).</summary>
    internal static byte[] Reply(Coverage coverage, ulong partition, string? node) =>
        JsonSerializer.SerializeToUtf8Bytes(new Placement(coverage.ToString(), partition, node));

    /// <summary>The reply's coverage, partition and node, or null when it is malformed (a coverage not named exactly)
    /// or not shaped as its coverage says.</summary>
    internal static (Coverage Coverage, ulong Partition, string? Node)? ReadReply(byte[]? payload)
    {
        if (
            Read<Placement>(payload)
            is not { Coverage: string name, Partition: ulong partition } reply
        )
            return null;
        Coverage? coverage = name switch
        {
            nameof(Coverage.Online) => Coverage.Online,
            nameof(Coverage.Offline) => Coverage.Offline,
            nameof(Coverage.None) => Coverage.None,
            _ => null,
        };
        bool shaped = coverage switch
        {
            Coverage.Online => partition != 0 && reply.Node != null,
            Coverage.Offline => partition != 0 && reply.Node == null,
            Coverage.None => partition == 0 && reply.Node == null,
            _ => false,
        };
        return shaped ? (coverage!.Value, partition, reply.Node) : null;
    }

    private static T? Read<T>(byte[]? payload)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload ?? Array.Empty<byte>());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
