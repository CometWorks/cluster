#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>A respawn block on the lobby station, as the node sees it. The wire form of the admin contract's
/// <c>LobbySpawnBlock</c> (lobbySpawn=v1).</summary>
internal sealed record LobbySpawnBlockState(
    long EntityId,
    string Name,
    string BlockType,
    bool Working,
    bool Marked,
    string? Fault = null
);

/// <summary>The wire form of the admin contract's <c>LobbySpawn</c>.</summary>
internal sealed record LobbySpawnState(
    string Selection,
    LobbySpawnBlockState? Block,
    int Candidates,
    int Marked,
    string? Warning,
    LobbySpawnBlockState[]? Blocks = null
);

/// <summary>The native request can arrive before the player's replication endpoint is ready.
/// Retain it until the node supplies a body or the guest binding ends.</summary>
internal sealed class GuestRespawnRequests
{
    private readonly ConcurrentDictionary<ulong, byte> pending = new();

    internal void Request(ulong client) => pending[client] = 0;

    internal bool Ready(ulong client, bool worldReady) => worldReady && pending.ContainsKey(client);

    internal void Clear(ulong client) => pending.TryRemove(client, out _);
}

/// <summary>
/// lobbySpawn=v1: which respawn block guests waiting for whitelist approval land at. The landing is always a working
/// respawn block on the lobby station. With one, it is used. With several, the one whose Custom Data carries
/// <see cref="Marker"/>; with none or several marked, the lowest entity ID (among the marked ones, if any) and a
/// warning. Without a working block the lobby has no landing. Pure, so the Gateway self-test runs it
/// (Docs/Gateway/Lobby.md "Guest landing").
/// </summary>
internal static class LobbySpawnPolicy
{
    internal const string Marker = "[lobby-spawn]";
    internal const string ByMarker = "marker";
    internal const string OnlyBlock = "only";
    internal const string ByDefault = "default";
    internal const string NoBlock = "none";
    internal const int MaxBlocks = 64;

    internal const string NoBlockWarning =
        "The lobby station has no working respawn block (medical room, cryo chamber or survival kit). Guests wait until one is working.";

    /// <summary>A line of the Custom Data equals the marker, ignoring case and surrounding whitespace.</summary>
    internal static bool IsMarked(string? customData)
    {
        if (
            string.IsNullOrEmpty(customData)
            || customData!.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) < 0
        )
            return false;
        foreach (var line in customData.Split('\n'))
            if (string.Equals(line.Trim(), Marker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static string Describe(LobbySpawnBlockState block) =>
        $"\"{block.Name}\" ({block.BlockType}, {block.EntityId})";

    internal static LobbySpawnState Select(IEnumerable<LobbySpawnBlockState> blocks)
    {
        var all = blocks
            .GroupBy(b => b.EntityId)
            .Select(g => g.First())
            .OrderBy(b => b.EntityId)
            .ToArray();
        var working = all.Where(b => b.Working).ToArray();
        var marked = working.Where(b => b.Marked).ToArray();
        LobbySpawnBlockState? chosen;
        string selection;
        var warnings = new List<string>();
        if (working.Length == 0)
        {
            chosen = null;
            selection = NoBlock;
            warnings.Add(NoBlockWarning);
        }
        else if (working.Length == 1)
        {
            chosen = working[0];
            selection = OnlyBlock;
        }
        else if (marked.Length == 1)
        {
            chosen = marked[0];
            selection = ByMarker;
        }
        else
        {
            chosen = marked.Length > 1 ? marked[0] : working[0];
            selection = ByDefault;
            warnings.Add(
                marked.Length == 0
                    ? $"The lobby station has {working.Length} working respawn blocks and none is marked. Mark the primary spawn point with {Marker} in its Custom Data; otherwise {Describe(chosen)} is used."
                    : $"{marked.Length} working respawn blocks are marked {Marker}. Keep the marker on one; until then {Describe(chosen)} is used."
            );
        }
        foreach (var broken in all.Where(b => b.Marked && !b.Working))
            warnings.Add(
                $"Marked spawn point {Describe(broken)} is not working ({broken.Fault ?? "unpowered"})."
                    + (chosen != null ? $" {Describe(chosen)} is used instead." : "")
            );
        return new(
            selection,
            chosen,
            working.Length,
            marked.Length,
            warnings.Count == 0 ? null : string.Join(" ", warnings),
            all.Take(MaxBlocks).ToArray()
        );
    }
}
