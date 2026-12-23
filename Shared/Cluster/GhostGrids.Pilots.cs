using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;

namespace ClusterPlugin;

/// <summary>SE-3032: what the ghost characters need to know of the ghost grids: which node is fed the grid a pilot
/// sits in, and which node a ghost grid shown here comes from.</summary>
internal static partial class GhostGrids
{
    /// <summary>Any thread. Whether this node feeds the pose of a grid to some node.</summary>
    internal static bool Feeds => !Subscribers.IsEmpty;

    /// <summary>Game thread. Every node that is fed grids of this node with somebody in a seat, with those characters.</summary>
    internal static IEnumerable<(string Node, long[] Pilots)> PilotsByViewer()
    {
        long now = Environment.TickCount64;
        foreach (Subscriber subscriber in Subscribers.Values)
        {
            if (now > subscriber.ExpiresMs)
                continue;
            long[] pilots = subscriber
                .Grids.Select(id => MyEntities.GetEntityById(id) as MyCubeGrid)
                .Where(grid => grid is { MarkedForClose: false } && grid.OccupiedBlocks.Count > 0)
                .SelectMany(grid => grid.OccupiedBlocks)
                .Select(seat => seat.Pilot)
                .Where(pilot => pilot != null && !GhostCharacters.IsGhost(pilot))
                .Select(pilot => pilot.EntityId)
                .ToArray();
            if (pilots.Length > 0)
                yield return (subscriber.Node, pilots);
        }
    }

    /// <summary>Game thread. Whether this node shows a ghost of that grid of that node.</summary>
    internal static bool ShowsGridOf(long grid, string source) =>
        Ghosts.TryGetValue(grid, out Ghost ghost) && ghost.Source == source;
}
