#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ClusterProtocol;

/// <summary>
/// The compatibility contract of this build (SE-2094): for every surface that crosses a process or a
/// build boundary, the version this build writes and the range of versions it reads. Two builds may run
/// in one cluster (an online roll-out, SE-2093) only when each reads what the other writes, on every
/// surface. Nodes and the World Authority send <see cref="Own"/> when they join and the Gateway refuses a
/// build it is not compatible with; <c>ClusterRegistry --compatibility</c> prints it for the release
/// package and the deploy tooling. See Docs/Compatibility.md for the rules of changing a surface.
/// </summary>
internal static class Compatibility
{
    /// <summary>One surface: <paramref name="Writes"/> is the version this build emits (0: it emits none
    /// yet), <paramref name="ReadsFrom"/>..<paramref name="ReadsTo"/> the versions it accepts.</summary>
    internal readonly record struct Surface(string Name, int Writes, int ReadsFrom, int ReadsTo);

    // Bump a surface in the pull request that changes it. A change old builds cannot read ships in two
    // releases: first the reader (ReadsTo goes up, Writes stays), then the writer.
    internal static readonly Surface[] Surfaces =
    {
        // Join request and reply, heartbeat and the other JSON calls of a node on the registry.
        new("registry-api", 2, 1, 2),
        // Gateway to node link: connect key SE-ClusterNodeLink-v4 and the NodeLinkMessage kinds.
        // 3: several messages in one (SE-3133). 4: before an attach, what the client has loaded (SE-3200).
        new("node-link", 4, 4, 4),
        // Node control server routes the Gateway and peer nodes call: unit flips, ghost feeds and shadows, adopt.
        new("node-control", 2, 1, 2),
        // The partition handover capture frame. Nothing writes or reads it since SE-2946; the entry stays so a build that
        // still declares the surface matches this one (a surface the other side writes and this build does not know is
        // a mismatch, Docs/Compatibility.md).
        new("handover-capture", 2, 2, 2),
        // Client state inside a handover (ClientHandoverCodec, magic CHV1), and the network ids in it, which every node
        // calculates (StableNetworkIds). 2: grids, bodies and safe zones have a range of their own (SE-3199).
        new("handover-client", 2, 2, 2),
        // Plugin states carried by a partition handover (PluginHandoverService); nothing carries them since SE-2946.
        new("handover-plugins", 1, 1, 1),
        // Partition save container (PartitionSaveFile: LegacyVersion 1, ProfileVersion 2), also the handover sector.
        new("partition-save", 2, 1, 2),
        // The delta body of a partition snapshot (magic MPSD). Nothing writes or reads it since SE-2946; kept like
        // handover-capture.
        new("partition-delta", 1, 1, 1),
        // Global state envelope and the payloads of the cluster's own subsystems, commands included.
        // 2: the safe zone reports carry only what changed (SE-2947).
        new("global-state", 2, 2, 2),
        // Optional gateway compression, only for nodes advertising a reader.
        new("global-brotli", 0, 1, 1),
        // Global command journal entries held by the Gateway.
        new("global-journal", 1, 1, 1),
        // World Authority global save (GlobalSaveFile: 1 is the body without magic, 2 has BodyMagic).
        new("global-save", 2, 1, 2),
        // Voxel journal entries and batches (VoxelJournalCodec, VoxelJournalService).
        new("voxel-journal", 1, 1, 1),
        // The registry's files (GatewayRegistry WAL and snapshot records CGR1 to CGR3), read by the next Gateway build.
        new("registry-store", 3, 1, 3),
        // Plugin bus requests and messages (PluginProtocol.cs, shared with Magnetar's PluginSdk).
        new("plugin-bus", 1, 1, 1),
        // SE-2096: no format, a behavior. A node that reads 1 holds its World Authority commands while the
        // Gateway freezes them for a World Authority swap, instead of failing them. Writes 0, so it never
        // refuses a peer; the Gateway refuses a swap while a node without it runs.
        new("global-freeze", 0, 1, 1),
        // SE-2104: no format, a behavior. A node that reads 1 keeps its World Authority commands through a Gateway
        // swap: while frozen it holds a command it cannot send until its link is back, and sends its unanswered ones
        // again on the new Gateway (the World Authority answers a repeated operation id once). Writes 0, so it never
        // refuses a peer; the Gateway refuses a swap while a node without it runs.
        new("gateway-swap", 0, 1, 1),
        new("maintenance-pause", 0, 1, 1),
        // SE-3067: the relays' IPC with the Gateway (RelayIpcServer.Version). An online roll leaves the relays on their old
        // build until the next start, so the Gateway refuses a swap onto a build that cannot read the version it speaks
        // with them. Writes 0: nodes never see it, and builds from before it would refuse an unknown surface.
        new("relay-ipc", 0, 4, 4),
    };

    internal static bool CanPause(string? text) =>
        Parse(text) is { } surfaces
        && surfaces.Any(x => x.Name == "maintenance-pause" && x.ReadsFrom <= 1 && 1 <= x.ReadsTo);

    internal static bool ReadsCompressedGlobals(string? text) =>
        Parse(text) is { } surfaces
        && surfaces.Any(x => x.Name == "global-brotli" && x.ReadsFrom <= 1 && 1 <= x.ReadsTo);

    /// <summary>SE-2096: whether a node with the contract text <paramref name="text"/> holds its commands
    /// across a World Authority swap's freeze.</summary>
    internal static bool HoldsAcrossFreeze(string? text) =>
        Parse(text) is { } surfaces
        && surfaces.Any(x => x.Name == "global-freeze" && x.ReadsFrom <= 1 && 1 <= x.ReadsTo);

    /// <summary>SE-2104: whether a node with the contract text <paramref name="text"/> keeps its commands across a
    /// Gateway swap, when the Gateway process is replaced under a freeze.</summary>
    internal static bool HoldsAcrossGatewaySwap(string? text) =>
        Parse(text) is { } surfaces
        && surfaces.Any(x => x.Name == "gateway-swap" && x.ReadsFrom <= 1 && 1 <= x.ReadsTo);

    /// <summary>This build's contract as sent in the join request: <c>name=writes:from-to;...</c>.</summary>
    internal static readonly string Own = Encode(Surfaces);

    internal static string Encode(IEnumerable<Surface> surfaces) =>
        string.Join(
            ";",
            surfaces.Select(x =>
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}={1}:{2}-{3}",
                    x.Name,
                    x.Writes,
                    x.ReadsFrom,
                    x.ReadsTo
                )
            )
        );

    /// <summary>Parses <see cref="Encode"/>'s text; null when it is malformed.</summary>
    internal static Surface[]? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var result = new List<Surface>();
        foreach (string item in text.Split(';'))
        {
            // Names contain '-', so the name is cut off at '=' first.
            int equals = item.IndexOf('=');
            string[] parts =
                equals < 0
                    ? Array.Empty<string>()
                    : new[] { item.Substring(0, equals) }
                        .Concat(item.Substring(equals + 1).Split(':', '-'))
                        .ToArray();
            if (
                parts.Length != 4
                || parts[0].Length == 0
                || !int.TryParse(
                    parts[1],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int writes
                )
                || !int.TryParse(
                    parts[2],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int from
                )
                || !int.TryParse(
                    parts[3],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int to
                )
                || from > to
                || result.Any(x => x.Name == parts[0])
            )
                return null;
            result.Add(new Surface(parts[0], writes, from, to));
        }
        return result.ToArray();
    }

    /// <summary>Why builds <paramref name="a"/> and <paramref name="b"/> may not run together, or null
    /// when each reads everything the other writes. The names label the sides in the message.</summary>
    internal static string? Mismatch(
        IReadOnlyCollection<Surface> a,
        IReadOnlyCollection<Surface> b,
        string aName,
        string bName
    ) => Unread(a, b, aName, bName) ?? Unread(b, a, bName, aName);

    private static string? Unread(
        IReadOnlyCollection<Surface> writer,
        IReadOnlyCollection<Surface> reader,
        string writerName,
        string readerName
    )
    {
        foreach (Surface written in writer)
        {
            if (written.Writes == 0)
                continue;
            Surface read = reader.FirstOrDefault(x => x.Name == written.Name);
            if (read.Name is null)
                return $"{written.Name}: {writerName} writes {written.Writes}, {readerName} does not know the surface";
            if (written.Writes < read.ReadsFrom || written.Writes > read.ReadsTo)
                return $"{written.Name}: {writerName} writes {written.Writes}, {readerName} reads {read.ReadsFrom}-{read.ReadsTo}";
        }
        return null;
    }

    /// <summary>Why a joining build with the contract text <paramref name="theirs"/> is refused by this
    /// build, or null when the two may run together.</summary>
    internal static string? Refusal(string? theirs)
    {
        Surface[]? parsed = Parse(theirs);
        if (parsed is null)
            return string.IsNullOrWhiteSpace(theirs)
                ? "the build declares no compatibility contract"
                : "malformed compatibility contract";
        return Mismatch(parsed, Surfaces, "the node", "the Gateway");
    }

    /// <summary>The contract as the JSON the deploy tooling compares (scripts/deploy-octahedron/compat.py).</summary>
    internal static string Json(string version) =>
        "{\"component\":\"cluster\",\"version\":\""
        + version
        + "\",\"surfaces\":{"
        + string.Join(
            ",",
            Surfaces.Select(x =>
                string.Format(
                    CultureInfo.InvariantCulture,
                    "\"{0}\":{{\"writes\":{1},\"reads\":[{2},{3}]}}",
                    x.Name,
                    x.Writes,
                    x.ReadsFrom,
                    x.ReadsTo
                )
            )
        )
        + "}}";
}
