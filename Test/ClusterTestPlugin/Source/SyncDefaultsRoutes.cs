using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Sync;
using VRage.Utils;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3168: the values the game saves of a block, but doesn't put back into what it syncs when it builds the block from
/// the save. A client that keeps its copy over a node change would take the value there, mostly 0, for a change.
/// </summary>
internal static class SyncDefaultsRoutes
{
    public static void Register() =>
        // GET /sync-defaults[?all=1]: one block of every class, every synced value set to another one, saved and built
        // again. "lost": saved, but the new block syncs another value. all: with the values nothing saves.
        TestRoutes.Add(
            "GET",
            "/sync-defaults",
            context =>
            {
                bool all = TestRoutes.Query(context, "all", "0") == "1";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Look(all)));
            }
        );

    private static object Look(bool all)
    {
        var seen = new HashSet<string>();
        List<string> lost = [],
            unsaved = [],
            untried = [],
            failed = [];
        int blocks = 0,
            values = 0;
        foreach (
            MyCubeBlockDefinition definition in MyDefinitionManager
                .Static.GetAllDefinitions()
                .OfType<MyCubeBlockDefinition>()
                .Where(one => one.Enabled)
        )
        {
            MyCubeGrid grid = null;
            try
            {
                grid = Build(definition);
                MyCubeBlock block = grid?.CubeBlocks.FirstOrDefault()?.FatBlock;
                if (block is not MySyncedBlock { SyncType: { } sync })
                    continue;
                string names = string.Join(",", sync.Properties.Select(one => one.DebugName));
                if (!seen.Add(block.GetType().Name + names))
                    continue;
                blocks++;
                for (int i = 0; i < sync.Properties.Count; i++)
                {
                    SyncBase value = sync.Properties[i];
                    string what =
                        $"{block.GetType().Name}.{value.DebugName} ({value.ValueType.Name}, {definition.Id.SubtypeName})";
                    try
                    {
                        object[] others = [.. Others(Get(value), value.ValueType)];
                        if (others.Length == 0)
                        {
                            untried.Add(what);
                            continue;
                        }
                        values++;
                        // A block takes only a value in its range, so one of the others has to come back. The one it had
                        // and both states of a switch always have to.
                        object first = Get(value);
                        bool saved = false,
                            back = false;
                        string wrong = null;
                        foreach (object other in others)
                        {
                            string before = Text(grid);
                            Set(value, other);
                            if (Text(grid) == before)
                                continue;
                            saved = true;
                            object now = Get(value);
                            object again = Rebuilt(grid, i);
                            if (Same(now, again))
                                back = true;
                            else
                                wrong ??= $"{Show(now)} is {Show(again)}";
                        }
                        if (saved)
                        {
                            Set(value, first);
                            object again = Rebuilt(grid, i);
                            if (!Same(Get(value), again))
                                (wrong, back) = (
                                    $"{Show(first)}, as built, is {Show(again)}",
                                    false
                                );
                        }
                        if (saved && !back)
                            lost.Add($"{what}: {wrong}");
                        if (!saved)
                            unsaved.Add(what);
                    }
                    catch (Exception exception)
                    {
                        failed.Add(what + ": " + Short(exception));
                    }
                }
            }
            catch (Exception exception)
            {
                failed.Add(definition.Id + ": " + Short(exception));
            }
            finally
            {
                grid?.Close();
            }
        }
        return new
        {
            blocks,
            values,
            lost,
            untried,
            failed,
            unsaved = all ? unsaved : [],
        };
    }

    internal static MyCubeGrid Build(MyCubeBlockDefinition definition)
    {
        var block = (MyObjectBuilder_CubeBlock)
            MyObjectBuilderSerializerKeen.CreateNewObject(definition.Id);
        block.EntityId = MyEntityIdentifier.AllocateId();
        var builder = new MyObjectBuilder_CubeGrid
        {
            EntityId = MyEntityIdentifier.AllocateId(),
            GridSizeEnum = definition.CubeSize,
            PersistentFlags = MyPersistentEntityFlags2.InScene,
            PositionAndOrientation = new MyPositionAndOrientation(
                new Vector3D(9e5),
                Vector3.Forward,
                Vector3.Up
            ),
        };
        builder.CubeBlocks.Add(block);
        return Create(builder);
    }

    private static MyCubeGrid Create(MyObjectBuilder_CubeGrid builder) =>
        MyEntities.CreateFromObjectBuilder(builder, fadeIn: false) as MyCubeGrid;

    private static object Rebuilt(MyCubeGrid grid, int property)
    {
        var builder = (MyObjectBuilder_EntityBase)grid.GetObjectBuilder();
        MyEntities.RemapObjectBuilder(builder);
        MyCubeGrid again = Create((MyObjectBuilder_CubeGrid)builder);
        try
        {
            var block = (MySyncedBlock)again.CubeBlocks.First().FatBlock;
            return Get(block.SyncType.Properties[property]);
        }
        finally
        {
            again.Close();
        }
    }

    private static string Text(MyCubeGrid grid)
    {
        using var stream = new MemoryStream();
        MyObjectBuilderSerializerKeen.SerializeXML(stream, grid.GetObjectBuilder());
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static object Get(SyncBase value) =>
        value.GetType().GetProperty("Value").GetValue(value);

    private static void Set(SyncBase value, object other) =>
        value.GetType().GetProperty("Value").SetValue(value, other);

    private static bool Same(object a, object b) =>
        a is float x && b is float y
            ? x.Equals(y) || Math.Abs(x - y) <= 1e-3f * Math.Max(1, Math.Abs(x))
        : a is Color c && b is Color d
            ? Math.Abs(c.R - d.R) + Math.Abs(c.G - d.G) + Math.Abs(c.B - d.B) <= 3
        : Equals(a, b);

    /// <summary>Several, since a block takes only those in its range.</summary>
    internal static IEnumerable<object> Others(object now, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        IEnumerable<object> some =
            type == typeof(bool) ? [now is not true]
            : type == typeof(float) ? [.. new[] { 0.3f, 0.7f, 3f, 12f, 70f, 600f }.Cast<object>()]
            : type == typeof(double) ? [0.3, 3.0, 70.0]
            : type == typeof(int) ? [1, 2, 7]
            : type == typeof(long) ? [7L]
            : type == typeof(byte) ? [(byte)1, (byte)3]
            : type == typeof(string) ? ["some text"]
            : type == typeof(Color) ? [new Color(10, 200, 30, 255)]
            : type == typeof(Vector2) ? [new Vector2(0.1f, 0.2f)]
            : type == typeof(Vector3) ? [new Vector3(0.1f, 0.2f, 0.3f)]
            : type == typeof(Vector3D) ? [new Vector3D(10, 20, 30)]
            : type == typeof(MyFixedPoint) ? [(MyFixedPoint)3]
            : type == typeof(MyStringHash) ? [MyStringHash.GetOrCompute("Default")]
            : type.GetField("Elevation") != null ? [Turned(type)]
            : type.IsEnum ? Enum.GetValues(type).Cast<object>()
            : [];
        return some.Where(one => !Equals(one, now));
    }

    /// <summary>Where a turret or a searchlight points, a struct of its own in each class.</summary>
    private static object Turned(Type type)
    {
        object turned = Activator.CreateInstance(type);
        type.GetField("Rotation").SetValue(turned, 0.3f);
        type.GetField("Elevation").SetValue(turned, 0.2f);
        return turned;
    }

    internal static string Show(object value) =>
        value?.GetType().GetField("Elevation") is { } elevation
            ? $"{value.GetType().GetField("Rotation").GetValue(value)}/{elevation.GetValue(value)}"
            : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);

    internal static string Short(Exception exception)
    {
        while (exception.InnerException != null)
            exception = exception.InnerException;
        return exception.GetType().Name
            + " "
            + exception.Message
            + exception.StackTrace?.Split('\n')[0];
    }
}
