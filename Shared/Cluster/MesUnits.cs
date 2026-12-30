using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.ObjectBuilders;
using VRage.Game.ObjectBuilders.Components;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// SE-2130: which grids a Modular Encounters Systems spawn made, and whether a unit of them holds anything else. The
/// Registry limits the encounters per cube of space and removes offline encounter units above a limit with these facts
/// (ClusterRegistry/NpcEncounters.cs, OfflineNpcCleanup.cs).
///
/// MES writes its record (NpcData, protobuf) into the mod storage of the biggest grid of each prefab it spawns. The
/// record has the spawn group's name and an identifier <c>yyyyMMddhhmmssfff-N</c>. N goes up with each prefab, so the
/// prefabs of one spawn, all made in one game update, have the same time and consecutive numbers.
/// </summary>
internal static class MesUnits
{
    /// <summary>
    /// In place of a spawn: a record without an identifier. MES writes a blank one onto every grid of an NPC or of nobody
    /// that it didn't spawn on this server, so also over its own record after a handover. It tells that MES watched the
    /// grid as an NPC's, not that MES spawned it. The Registry knows this value too (NpcEncounters.Emptied).
    /// </summary>
    internal const string Emptied = "emptied";

    /// <summary>MES's storage keys, today's and the one from before.</summary>
    internal static readonly Guid[] RecordKeys =
    {
        new("29ffd684-13d7-4045-bf76-cd48bf80e36a"),
        new("ad4dbd09-359d-48f5-9f48-54d352b59171"),
    };

    private const int GroupNameField = 4;
    private const int IdentifierField = 28;

    /// <summary>What the Registry keeps of a unit's save. Stay = why the unit has to stay, empty when nothing in it
    /// speaks against its removal. Spawns = the spawn (<see cref="SpawnOf(string)"/>) of each grid that has a
    /// record. Faction = the tag of the faction that owns most of its blocks.</summary>
    internal sealed record Facts(string Stay, Dictionary<long, string> Spawns, string Faction);

    /// <summary>The spawn a record names, <c>milliseconds:N:group</c>, or <see cref="Emptied"/> without an identifier,
    /// which MES gives only to the grids it spawned; empty without a record or with a damaged one.</summary>
    internal static string SpawnOf(string record)
    {
        if (string.IsNullOrEmpty(record))
            return "";
        string group = null,
            identifier = null;
        try
        {
            byte[] data = Convert.FromBase64String(record);
            if (
                !ImportRoundTrip.TryWalkProtobuf(
                    data,
                    (field, _, payload, end) =>
                    {
                        if (field == GroupNameField)
                            group = Encoding.UTF8.GetString(data, payload, end - payload);
                        else if (field == IdentifierField)
                            identifier = Encoding.UTF8.GetString(data, payload, end - payload);
                    }
                )
            )
                return "";
        }
        catch (FormatException)
        {
            return "";
        }
        if (string.IsNullOrEmpty(identifier))
            return Emptied;
        int dash = identifier.IndexOf('-');
        return
            dash > 0
            // MES formats the hour with hh: the 12-hour clock.
            && DateTime.TryParseExact(
                identifier.AsSpan(0, dash),
                "yyyyMMddhhmmssfff",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTime at
            )
            && int.TryParse(
                identifier.AsSpan(dash + 1),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out int number
            )
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{at.Ticks / TimeSpan.TicksPerMillisecond}:{number}:{group}"
            )
            : "";
    }

    /// <summary>Game thread: the spawn of a loaded grid.</summary>
    internal static string SpawnOf(MyCubeGrid grid)
    {
        if (grid.Storage is { } storage)
            foreach (Guid key in RecordKeys)
                if (storage.TryGetValue(key, out string record))
                    return SpawnOf(record);
        return "";
    }

    internal static string SpawnOf(MyObjectBuilder_CubeGrid grid) =>
        Best(RecordKeys.Select(key => SpawnOf(BlockBuilderEntry.Read(grid, key))));

    /// <summary>The first spawn, else <see cref="Emptied"/> when one of them is.</summary>
    internal static string Best(IEnumerable<string> spawns) =>
        spawns.Where(spawn => spawn != "").OrderBy(spawn => spawn == Emptied).FirstOrDefault()
        ?? "";

    /// <summary>
    /// The spawn of each census row of a unit. The record can be on a subgrid, which has no row, when that is the
    /// biggest grid of the prefab: a row without a record then takes it over.
    /// </summary>
    internal static Func<long, string> SpawnsOfRows(
        IReadOnlyDictionary<long, string> spawns,
        IReadOnlySet<long> rows
    )
    {
        string subgrid = Best(
            spawns.Where(x => !rows.Contains(x.Key)).OrderBy(x => x.Key).Select(x => x.Value)
        );
        return grid => Best([spawns.GetValueOrDefault(grid, ""), subgrid]);
    }

    /// <summary>
    /// Any thread: the facts of a unit's save. Every owner and builder of a block counts, not only the big owners: one
    /// battery a player built onto an encounter keeps it. An owner nobody knows keeps it too.
    /// </summary>
    internal static Facts Of(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        IEnumerable<MyObjectBuilder_EntityBase> loose
    )
    {
        Dictionary<long, string> spawns = grids
            .Select(grid => (grid.EntityId, Spawn: SpawnOf(grid)))
            .Where(x => x.Spawn != "")
            .ToDictionary(x => x.EntityId, x => x.Spawn);
        long owner =
            grids
                .SelectMany(grid => grid.CubeBlocks)
                .Where(block => block.Owner != 0)
                .GroupBy(block => block.Owner)
                .MaxBy(blocks => blocks.Count())
                ?.Key
            ?? 0;
        return new Facts(
            StayOf(grids, loose),
            spawns,
            MySession.Static.Factions.TryGetPlayerFaction(owner)?.Tag ?? "none"
        );
    }

    private static string StayOf(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        IEnumerable<MyObjectBuilder_EntityBase> loose
    )
    {
        if (
            loose?.Any(entity =>
                entity is MyObjectBuilder_Character or MyObjectBuilder_InventoryBagEntity
            ) == true
        )
            return "body or bag aboard";
        MyPlayerCollection players = MySession.Static.Players;
        var owners = new HashSet<long>();
        var builders = new HashSet<long>();
        foreach (MyObjectBuilder_CubeBlock block in grids.SelectMany(grid => grid.CubeBlocks))
        {
            owners.Add(block.Owner);
            builders.Add(block.BuiltBy);
            if (block is MyObjectBuilder_Cockpit { Pilot: not null } || HasSeated(block))
                return "body or bag aboard";
        }
        owners.Remove(0);
        builders.Remove(0);
        if (
            owners.Any(owner => !players.IdentityIsNpc(owner))
            || builders.Any(builder =>
                !players.IdentityIsNpc(builder) && players.TryGetIdentity(builder) != null
            )
        )
            return "player or pilot blocks";
        foreach (MyObjectBuilder_CubeGrid grid in grids)
            if (NpcCensusService.KindOf(grid.EntityId, null) == NpcCensusService.GridKind.Keep)
                return "kept faction or station";
        var keep = new HashSet<string>(
            ClusterConfig
                .Get("npc.offlineKeepFactions")
                .Split(',', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase
        );
        return
            owners.Any(owner =>
                NpcCensusService.KindOf(0, new List<long> { owner })
                == NpcCensusService.GridKind.Keep
            )
            || owners
                .Concat(builders)
                .Any(id =>
                    MySession.Static.Factions.TryGetPlayerFaction(id) is { } faction
                    && keep.Contains(faction.Tag)
                )
            ? "kept faction or station"
            : "";
    }

    /// <summary>A body in a seat or a cryo chamber, saved as a child of the block.</summary>
    private static bool HasSeated(MyObjectBuilder_CubeBlock block) =>
        block.ComponentContainer?.Components?.Any(data =>
            data.Component is MyObjectBuilder_HierarchyComponentBase hierarchy
            && hierarchy.Children?.Any(child => child is MyObjectBuilder_Character) == true
        ) == true;
}
