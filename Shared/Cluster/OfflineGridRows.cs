using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ObjectBuilders.SafeZone;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// SE-810: the grids of a partition going offline, for the registry's offline row (ClusterRegistry/OfflineGrids.cs), so plugins
/// can tell a player's grids in offline partitions without loading any. The row's fields: id, n(ame), l(arge), s(tatic),
/// b(locks), x, y, z, o(wners: the big owners), g (physical group) and mg (mechanical group, SE-2492): their smallest entity
/// ids, u(sage: what the blocks count against their builders' block limits, SE-2021), sz (safe zone blocks whose zone is on,
/// SE-2477: i(d), o(wner), b(uilder)).
/// </summary>
internal static class OfflineGridRows
{
    /// <summary>Game thread: the live grids among the members of an offline offer.</summary>
    public static object[] Rows(IEnumerable<MyEntity> members)
    {
        var stations = new HashSet<long>(
            MySession
                .Static.Factions.SelectMany(faction => faction.Value.Stations)
                .Select(station => station.StationEntityId)
        );
        return members
            .OfType<MyCubeGrid>()
            .Select(grid =>
            {
                VRageMath.Vector3D position = grid.PositionComp.GetPosition();
                MyTerminalBlock[] terminals = grid.GetFatBlocks()
                    .OfType<MyTerminalBlock>()
                    .ToArray();
                return (object)
                    new
                    {
                        id = grid.EntityId,
                        n = grid.DisplayName,
                        l = grid.GridSizeEnum == MyCubeSize.Large,
                        s = grid.IsStatic,
                        b = grid.BlocksCount,
                        x = position.X,
                        y = position.Y,
                        z = position.Z,
                        o = grid.BigOwners.ToArray(),
                        // The blocks' mass, the same for a static grid, whose physics has none, and a movable one: no cargo or tank fill
                        m = grid.GetBlocks().Sum(block => (double)block.GetMass()),
                        g = MyCubeGridGroups
                            .Static?.Physical.GetGroup(grid)
                            ?.Nodes.Min(node => node.NodeData.EntityId)
                            ?? grid.EntityId,
                        mg = MyCubeGridGroups
                            .Static?.Mechanical.GetGroup(grid)
                            ?.Nodes.Min(node => node.NodeData.EntityId)
                            ?? grid.EntityId,
                        f = terminals.Any(block => block.IsFunctional),
                        p = terminals.Any(Producing),
                        t = stations.Contains(grid.EntityId),
                        u = Usage(
                            grid.GetBlocks()
                                .Select(block =>
                                    (
                                        block.BuiltBy,
                                        block.BlockDefinition,
                                        block.ComponentStack.IsFunctional
                                    )
                                )
                        ),
                        sz = grid.GetFatBlocks()
                            .OfType<MySafeZoneBlock>()
                            .Where(block =>
                                block.m_safeZoneManager?.SafeZoneEntityId is { } id && id != 0
                            )
                            .Select(block => SafeZone(block.EntityId, block.OwnerId, block.BuiltBy))
                            .ToArray(),
                    };
            })
            .ToArray();
    }

    private static object SafeZone(long block, long owner, long builder) =>
        new
        {
            i = block,
            o = owner,
            b = builder,
        };

    /// <summary>
    /// Game thread: the partition report's "grids" (PartitionManager.ReportJson) for the registry's grid census
    /// (ClusterRegistry/GridCensus.cs): the live grids among the members as <see cref="GridRowJson"/> rows.
    /// </summary>
    public static string RowsJson(IEnumerable<long> members)
    {
        StringBuilder rows = null;
        foreach (long member in members)
        {
            if (
                !MyEntities.TryGetEntityById(member, out MyEntity entity)
                || entity is not MyCubeGrid grid
                || grid.Closed
                || grid.MarkedForClose
            )
                continue;
            VRageMath.Vector3D position = grid.PositionComp.GetPosition();
            GridRowJson.Append(
                rows ??= new StringBuilder(),
                grid.EntityId,
                grid.DisplayName,
                grid.GridSizeEnum == MyCubeSize.Large,
                grid.IsStatic,
                grid.BlocksCount,
                position.X,
                position.Y,
                position.Z,
                grid.BigOwners
            );
        }
        return rows?.ToString() ?? string.Empty;
    }

    private static bool Producing(MyTerminalBlock block) =>
        block.IsFunctional
        && block switch
        {
            MyBatteryBlock battery => battery.CurrentStoredPower > 0,
            MyFueledPowerProducer fueled => fueled.SourceComp.HasCapacityRemainingByType(
                MyResourceDistributorComponent.ElectricityId
            ),
            _ => block is Sandbox.ModAPI.Ingame.IMyPowerProducer,
        };

    /// <summary>Any thread: what a save can tell, for a row that went offline before the offer carried them. The rest stays unknown.</summary>
    public static object[] Rows(IEnumerable<MyObjectBuilder_EntityBase> entities) =>
        entities
            .OfType<MyObjectBuilder_CubeGrid>()
            .Select(grid =>
            {
                VRageMath.Vector3D position =
                    grid.PositionAndOrientation?.Position ?? VRageMath.Vector3D.Zero;
                return (object)
                    new
                    {
                        id = grid.EntityId,
                        n = grid.DisplayName,
                        l = grid.GridSizeEnum == MyCubeSize.Large,
                        s = grid.IsStatic,
                        b = grid.CubeBlocks.Count,
                        x = position.X,
                        y = position.Y,
                        z = position.Z,
                        o = BigOwners(grid),
                        u = Usage(
                            grid.CubeBlocks.Select(block =>
                                MyDefinitionManager.Static.TryGetCubeBlockDefinition(
                                    block.GetId(),
                                    out MyCubeBlockDefinition definition
                                )
                                    ? (
                                        block.BuiltBy,
                                        definition,
                                        new MyComponentStack(
                                            definition,
                                            block.IntegrityPercent,
                                            block.BuildPercent
                                        ).IsFunctional
                                    )
                                    : (0L, null, false)
                            )
                        ),
                        sz = grid
                            .CubeBlocks.OfType<MyObjectBuilder_SafeZoneBlock>()
                            .Where(block => block.SafeZoneId != 0)
                            .Select(block => SafeZone(block.EntityId, block.Owner, block.BuiltBy))
                            .ToArray(),
                    };
            })
            .ToArray();

    /// <summary>
    /// SE-2021: per builder, what MySlimBlock.AddAuthorship adds to the block limits: the definition's PCU for a functional
    /// block, PCU_CONSTRUCTION_STAGE_COST for one under construction, the block, and its limit type when the world limits that
    /// type. A builder without an identity counts nothing, as there. The game takes it all off when the grid closes for the
    /// freeze, so the World Authority's PCU ledger adds it back from the offline row.
    /// </summary>
    internal static object[] Usage(
        IEnumerable<(long Builder, MyCubeBlockDefinition Definition, bool Functional)> blocks
    )
    {
        MySession session = MySession.Static;
        Dictionary<string, short> limited = session.BlockTypeLimits;
        return blocks
            .Where(block =>
                block.Builder != 0
                && block.Definition != null
                && session.Players.TryGetIdentity(block.Builder) != null
            )
            .GroupBy(block => block.Builder)
            .OrderBy(builder => builder.Key)
            .Select(builder =>
            {
                Dictionary<string, int> types = builder
                    .Select(block => block.Definition.GetLimitType())
                    .Where(type => type != null && limited.ContainsKey(type))
                    .GroupBy(type => type, StringComparer.Ordinal)
                    .ToDictionary(type => type.Key, type => type.Count(), StringComparer.Ordinal);
                return (object)
                    new
                    {
                        i = builder.Key,
                        p = builder.Sum(block =>
                            block.Functional
                                ? block.Definition.PCU
                                : MyCubeBlockDefinition.PCU_CONSTRUCTION_STAGE_COST
                        ),
                        b = builder.Count(),
                        t = types.Count == 0 ? null : types,
                    };
            })
            .ToArray();
    }

    /// <summary>As the game counts them: the owners with the most blocks.</summary>
    internal static long[] BigOwners(MyObjectBuilder_CubeGrid grid)
    {
        var counts = new Dictionary<long, int>();
        foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            if (block.Owner != 0)
                counts[block.Owner] = counts.GetValueOrDefault(block.Owner) + 1;
        if (counts.Count == 0)
            return Array.Empty<long>();
        int most = counts.Values.Max();
        return counts.Where(x => x.Value == most).Select(x => x.Key).ToArray();
    }
}
