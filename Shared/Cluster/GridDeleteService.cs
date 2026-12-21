using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// Admin removal of an unpiloted grid on the node that owns it (control route <c>/cluster/grid-delete</c>, #1334).
///
/// The octahedron load fleet leaves the ships of recycled and killed pilot clients where they stopped, and
/// every pilot flies to the same lane approach points: 191 'Ion Pilot-N' ships against 43-86 active pilots,
/// and 4 of 13 lane legs aborted on a leftover 1-7 m from the start. The Remote plugin's close_grid only
/// hides a grid from the calling client (T-0109). The owning node removes it the way the vanilla trash
/// collector does (<c>MySessionComponentTrash.RemoveGrid</c>: Close on the game thread), which every regular
/// node already does for trash: the grid's unit follows the close as it does for a trashed grid.
///
/// Refusals mirror <see cref="GridMoveService"/> - a grid someone is sitting in, a grid a player controls,
/// a grid mechanically attached to others, a grid frozen for a handover - plus two of its own:
/// <paramref name="name"/> must equal the grid's display name, so an id read from an older report never
/// removes something else, and a grid inside its import grace (its links are not re-formed
/// yet, so "attached" cannot be read) is left alone, as the trash leaves it. That is the first
/// <c>gridDelete.linkSettleSeconds</c> of an arrival only, not the rest of a recovery load's longer trash grace (SE-1317).
/// </summary>
internal static class GridDeleteService
{
    public static object Delete(long entityId, string name)
    {
        if (
            !MyEntities.TryGetEntityById(entityId, out MyEntity entity)
            || entity is not MyCubeGrid grid
        )
            return new
            {
                deleted = false,
                entityId,
                reason = "not a grid on this node",
            };
        if (grid.Closed || grid.MarkedForClose)
            return new
            {
                deleted = false,
                entityId,
                reason = "grid is closing",
            };
        if (grid.DisplayName != name)
            return new
            {
                deleted = false,
                entityId,
                reason = "name does not match",
                gridName = grid.DisplayName,
            };
        if (grid.GetTopMostParent() != grid)
            return new
            {
                deleted = false,
                entityId,
                reason = "not a top-level grid",
            };
        if (ClusterRuntime.IsFrozen(grid.EntityId))
            return new
            {
                deleted = false,
                entityId,
                reason = "frozen for a handover in progress",
            };
        if (MySessionComponentTrashPatch.LinksSettling(grid.EntityId))
            return new
            {
                deleted = false,
                entityId,
                reason = "arrived recently (import grace)",
            };
        long[] pilots = grid.GetFatBlocks<MyCockpit>()
            .Where(cockpit => cockpit.Pilot != null)
            .Select(cockpit => cockpit.Pilot.EntityId)
            .ToArray();
        if (pilots.Length > 0)
            return new
            {
                deleted = false,
                entityId,
                reason = "a cockpit holds a pilot",
                pilots,
            };
        long[] controllers = MySession
            .Static.Players.GetOnlinePlayers()
            .Where(player =>
                player.Controller?.ControlledEntity?.Entity?.GetTopMostParent() == grid
            )
            .Select(player => player.Identity.IdentityId)
            .ToArray();
        if (controllers.Length > 0)
            return new
            {
                deleted = false,
                entityId,
                reason = "a player controls it",
                controllers,
            };
        var group = MyCubeGridGroups.Static.Physical.GetGroup(grid);
        if (group != null && group.Nodes.Count > 1)
            return new
            {
                deleted = false,
                entityId,
                reason = "mechanically attached to other grids",
                attached = group
                    .Nodes.Select(node => node.NodeData.EntityId)
                    .Where(id => id != entityId)
                    .ToArray(),
            };
        var position = grid.PositionComp.GetPosition();
        int blocks = grid.BlocksCount;
        MyLog.Default?.WriteLineAndConsole(
            $"[ClusterPlugin] grid-delete removed grid '{name}' with entity id '{entityId}'"
                + $" ({blocks} blocks at {position.X:F0},{position.Y:F0},{position.Z:F0})"
        );
        grid.Close();
        // SE-2939: a unit's grid. The unit pass runs at once: it ends the unit when this was its last grid (the row
        // and its auto-save go, so no resume brings the grid back), else re-roots or splits what is left.
        long unit = UnitService.UnitOf(entityId);
        if (unit != 0 || UnitService.IsUnitGrid(entityId))
            GhostGrids.RequestUnitPass();
        return new
        {
            deleted = true,
            entityId,
            name,
            blocks,
            position = new[] { position.X, position.Y, position.Z },
            unit,
        };
    }
}
