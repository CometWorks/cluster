using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using VRage.Game.Entity;

namespace ClusterTestPlugin;

/// <summary>SE-3259: which grids a grid reaches over its antennas, as the terminal and remote control ask the game.</summary>
internal static class AntennaLinkRoutes
{
    public static void Register()
    {
        // GET /antenna-links?grid=&owner= -> {here, reached: [entity ids of grids and proxies], usable: [the same, that
        // OWNER may control], closed: antennas without an entity still in the sets of the grid's own antennas}
        TestRoutes.Add(
            "GET",
            "/antenna-links",
            context =>
            {
                long grid = long.Parse(
                    TestRoutes.Query(context, "grid"),
                    CultureInfo.InvariantCulture
                );
                long owner = long.Parse(
                    TestRoutes.Query(context, "owner", "0"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Links(grid, owner)));
            }
        );
    }

    private static object Links(long id, long owner)
    {
        if (
            !MyEntities.TryGetEntityById(id, out MyEntity entity)
            || entity is not MyCubeGrid { MarkedForClose: false } grid
        )
            return new { here = false };
        var output = new HashSet<MyDataBroadcaster>();
        MyAntennaSystem.Static.GetAllRelayedBroadcasters(grid, owner, mutual: true, output);
        return new
        {
            here = true,
            reached = output.Select(b => b.Info.EntityId).Distinct().ToArray(),
            usable = output
                .Where(b => b.CanBeUsedByPlayer(owner))
                .Select(b => b.Info.EntityId)
                .Distinct()
                .ToArray(),
            closed = grid.GetFatBlocks<MyRadioAntenna>()
                .Select(a => a.Components.Get<MyDataReceiver>())
                .Sum(r => r.BroadcastersInRange.Count(b => b.Entity == null)),
            remotes = grid.GetFatBlocks<MyRemoteControl>().Count(r => r.IsWorking),
        };
    }
}
