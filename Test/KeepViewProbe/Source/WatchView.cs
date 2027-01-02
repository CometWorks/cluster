using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage.Game.Entity;
using VRageMath;

namespace KeepViewProbe;

/// <summary>SE-3498: PATH.watch, "NUMBER": writes "watch" with that number: the grids and characters the client has, where
/// they are, whether they are drawn, and who sits where. Test/watch_view.py compares it with the node's
/// (GET /watch-view).</summary>
internal static class WatchView
{
    internal static void Answer(string path, IEnumerable<object> objects)
    {
        if (!File.Exists(path + ".watch"))
            return;
        string number = File.ReadAllText(path + ".watch");
        File.Delete(path + ".watch");
        try
        {
            Write(number, objects);
        }
        catch (Exception exception)
        {
            string error = exception
                .ToString()
                .Replace('\\', '/')
                .Replace('"', '\'')
                .ReplaceLineEndings(" ");
            Plugin.Write("watch", $",\"number\":{number},\"error\":\"{error}\"");
        }
    }

    private static void Write(string number, IEnumerable<object> objects)
    {
        // A grid the client refused is only among what the server sent, never among the entities.
        List<MyCubeGrid> grids = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Concat(objects.OfType<MyCubeGridReplicable>().Select(one => one.Instance))
            .Where(grid => grid is { MarkedForClose: false, IsPreview: false })
            .Distinct()
            .ToList();
        // A leftover body belongs to no network object any more.
        IEnumerable<MyCharacter> bodies = MyEntities
            .GetEntities()
            .OfType<MyCharacter>()
            .Concat(
                grids.SelectMany(grid => grid.GetFatBlocks<MyCockpit>()).Select(seat => seat.Pilot)
            )
            .Concat(objects.OfType<MyExternalReplicable<MyCharacter>>().Select(one => one.Instance))
            .Where(body => body is { MarkedForClose: false })
            .Distinct();
        Plugin.Write(
            "watch",
            $",\"number\":{number},\"grids\":[{string.Join(',', grids.Select(Grid))}],\"characters\":[{string.Join(',', bodies.Select(Body))}]"
        );
    }

    private static string Grid(MyCubeGrid grid)
    {
        IEnumerable<string> seats = grid.GetFatBlocks<MyCockpit>()
            .Where(seat => seat.Pilot != null)
            .Select(seat => $"\"{seat.EntityId}\":{seat.Pilot.EntityId}");
        return $"{{{Common(grid)},\"blocks\":{grid.BlocksCount},\"seats\":{{{string.Join(',', seats)}}}}}";
    }

    private static string Body(MyCharacter body) =>
        $"{{{Common(body)},\"seat\":{(body.Parent as MyCockpit)?.EntityId ?? 0}}}";

    private static string Common(MyEntity entity)
    {
        Vector3D at = entity.PositionComp.GetPosition();
        bool drawn =
            entity.InScene
            && entity.Render is { Visible: true } render
            && render.RenderObjectIDs?.Any(id => id != uint.MaxValue) == true;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"\"id\":{entity.EntityId},\"at\":[{at.X:R},{at.Y:R},{at.Z:R}],\"inScene\":{(entity.InScene ? "true" : "false")},\"drawn\":{(drawn ? "true" : "false")}"
        );
    }
}
