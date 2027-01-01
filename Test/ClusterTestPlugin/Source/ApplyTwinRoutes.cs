using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Sync;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3168: what a change that is applied to a block in place leaves as it was, while a block built from the new state has
/// it: a second copy of a value, which nothing saves and no comparison of saved states finds.
/// </summary>
internal static class ApplyTwinRoutes
{
    public static void Register() =>
        // GET /apply-twins?from=&count= -> for the block classes from.. : every value the appliers take is changed alone,
        // once in place and once by building the block from it; "left": the fields that differ then.
        TestRoutes.Add(
            "GET",
            "/apply-twins",
            context =>
            {
                int from = int.Parse(TestRoutes.Query(context, "from")),
                    count = int.Parse(TestRoutes.Query(context, "count"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Look(from, count)));
            }
        );

    private static MyCubeBlockDefinition[] m_classes;
    private static readonly List<string> Alone = [];

    /// <summary>One definition for each builder and block class with other fields.</summary>
    private static MyCubeBlockDefinition[] Classes()
    {
        var seen = new HashSet<string>();
        List<MyCubeBlockDefinition> found = [];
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
                grid = SyncDefaultsRoutes.Build(definition);
                if (
                    grid?.CubeBlocks.FirstOrDefault()?.FatBlock is { } block
                    && seen.Add(block.GetType().Name + string.Join(",", Kinds(block)))
                )
                    found.Add(definition);
            }
            catch (Exception exception)
            {
                Alone.Add(definition.Id + ": " + SyncDefaultsRoutes.Short(exception));
            }
            finally
            {
                grid?.Close();
            }
        }
        return [.. found];
    }

    private static List<string> Kinds(MyCubeBlock block)
    {
        List<string> kinds = [];
        foreach (MyComponentBase component in block.Components)
            kinds.Add(component.GetType().Name);
        return kinds;
    }

    private static object Look(int from, int count)
    {
        m_classes ??= Classes();
        List<string> left = [],
            failed = [],
            applied = [],
            rebuilt = [];
        foreach (MyCubeBlockDefinition definition in m_classes.Skip(from).Take(count))
        {
            MyCubeGrid first = null;
            try
            {
                first = SyncDefaultsRoutes.Build(definition);
                var plain = (MyObjectBuilder_CubeGrid)first.GetObjectBuilder();
                string type = first.CubeBlocks.First().FatBlock.GetType().Name;
                first.Close();
                first = null;
                foreach (
                    (string what, Action<MyObjectBuilder_CubeBlock> change, bool back) in Changes(
                            plain
                        )
                        .SelectMany(one =>
                            new[]
                            {
                                (one.What, one.Change, false),
                                ("back from " + one.What, one.Change, true),
                            }
                        )
                )
                    try
                    {
                        string[] fields = Try(plain, change, back, out string cause);
                        if (cause != null)
                            rebuilt.Add($"{type} {what}: {cause}");
                        else if (fields != null)
                            applied.Add($"{type} {what}");
                        foreach (string field in fields ?? [])
                            left.Add($"{type} {what}: {field}");
                    }
                    catch (Exception exception)
                    {
                        failed.Add($"{type} {what}: {SyncDefaultsRoutes.Short(exception)}");
                    }
            }
            catch (Exception exception)
            {
                failed.Add(definition.Id + ": " + SyncDefaultsRoutes.Short(exception));
            }
            finally
            {
                first?.Close();
            }
        }
        return new
        {
            classes = m_classes.Length,
            alone = from == 0 ? Alone : [],
            left,
            applied,
            rebuilt,
            failed,
        };
    }

    /// <summary>The fields and saved values that differ, null when the change changes nothing that is saved. cause: why the grid is built again
    /// for it, so that there is no second copy.</summary>
    private static string[] Try(
        MyObjectBuilder_CubeGrid plain,
        Action<MyObjectBuilder_CubeBlock> change,
        bool back,
        out string cause
    )
    {
        cause = null;
        var changed = Clone(plain);
        change(changed.CubeBlocks[0]);
        MyCubeGrid kept = null,
            built = null,
            twin = null;
        try
        {
            // What a block saves of it, not what it was asked for.
            built = Create(changed);
            var state = (MyObjectBuilder_CubeGrid)built.GetObjectBuilder();
            built.Close();
            if (back)
                (plain, state) = (state, Clone(plain));
            built = Create(state);
            twin = Create(state);
            kept = Create(plain);
            var old = (MyObjectBuilder_CubeGrid)kept.GetObjectBuilder();
            state.EntityId = old.EntityId;
            state.Name = old.Name;
            state.CubeBlocks[0].EntityId = old.CubeBlocks[0].EntityId;
            // The game's name of an entity, its id as a text.
            state.CubeBlocks[0].Name = old.CubeBlocks[0].Name;
            List<string> paths = DeltaClassifier.WithoutCounts(
                ImportRoundTrip.DiffPaths(old, state)
            );
            if (paths.Count == 0)
                return null;
            string rebuild = paths.FirstOrDefault(path =>
                DeltaClassifier.Classify(path) == DeltaClassifier.Tier.Rebuild
            );
            if (rebuild != null)
            {
                cause = DeltaClassifier.Where(rebuild);
                return null;
            }
            // As the grid left it here, when it was simulated before.
            if (
                kept.CubeBlocks.First().FatBlock is Sandbox.Game.Entities.MyBatteryBlock battery
                && paths.Exists(path => path.Contains("/CurrentStoredPower"))
            )
                battery.m_isFull.Value = true;
            try
            {
                DeltaAppliers.Apply(kept, old, state, paths, null);
            }
            catch (InvalidOperationException exception)
            {
                cause = exception.Message;
                return null;
            }
            // SE-3358: what the block saves, which the next node gets, is the new state too. A block just built can save
            // something else than it was built from.
            HashSet<string> own = Saved(twin, state).Select(DeltaClassifier.Where).ToHashSet();
            string[] unsaved =
            [
                .. Saved(kept, state)
                    .Where(path => !own.Contains(DeltaClassifier.Where(path)))
                    .Select(path =>
                        "saved "
                        + DeltaClassifier.Where(path)
                        + " is not "
                        + Cut(path[path.IndexOf(": ")..])
                    ),
            ];
            Dictionary<string, string> a = Fields(kept),
                b = Fields(built),
                c = Fields(twin);
            return
            [
                .. unsaved,
                .. b
                    .Keys.Union(a.Keys)
                    .Where(key =>
                        b.GetValueOrDefault(key) == c.GetValueOrDefault(key)
                        && a.GetValueOrDefault(key) != b.GetValueOrDefault(key)
                    )
                    .Select(key =>
                        $"{key} is {Cut(a.GetValueOrDefault(key))}, built {Cut(b.GetValueOrDefault(key))}"
                    ),
            ];
        }
        finally
        {
            kept?.Close();
            built?.Close();
            twin?.Close();
        }
    }

    private static List<string> Saved(MyCubeGrid grid, MyObjectBuilder_CubeGrid state)
    {
        var saved = (MyObjectBuilder_CubeGrid)grid.GetObjectBuilder();
        saved.EntityId = state.EntityId;
        saved.Name = state.Name;
        saved.CubeBlocks[0].EntityId = state.CubeBlocks[0].EntityId;
        saved.CubeBlocks[0].Name = state.CubeBlocks[0].Name;
        return DeltaClassifier.WithoutCounts(ImportRoundTrip.DiffPaths(state, saved));
    }

    private static string Cut(string text) =>
        text == null ? "missing"
        : text.Length > 60 ? text[..60]
        : text;

    private static MyObjectBuilder_CubeGrid Clone(MyObjectBuilder_CubeGrid grid) =>
        (MyObjectBuilder_CubeGrid)MyObjectBuilderSerializerKeen.Clone(grid);

    private static MyCubeGrid Create(MyObjectBuilder_CubeGrid builder)
    {
        MyObjectBuilder_CubeGrid own = Clone(builder);
        MyEntities.RemapObjectBuilder(own);
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilder(own, fadeIn: false);
    }

    // ------------------------------------------------------------------ the changes

    private static readonly HashSet<string> Taken =
    [
        .. (HashSet<string>)
            AccessTools.Field(typeof(DeltaClassifier), "BlockScalars").GetValue(null),
        "GunBase",
        "Queue",
        "OtherQueue",
        "MasterToSlaveGrid",
        "TargetData",
        "TargetAngularVelocity",
        "SelectedSounds",
    ];

    private static IEnumerable<(string What, Action<MyObjectBuilder_CubeBlock> Change)> Changes(
        MyObjectBuilder_CubeGrid grid
    )
    {
        MyObjectBuilder_CubeBlock block = grid.CubeBlocks[0];
        foreach (
            FieldInfo field in block
                .GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Where(field => Taken.Contains(field.Name))
        )
        {
            object now = field.GetValue(block);
            if (field.FieldType == typeof(MyObjectBuilder_ProductionBlock.QueueItem[]))
            {
                foreach (string plate in new[] { "SteelPlate", "IronOreToIngot" })
                    yield return (
                        field.Name + " " + plate,
                        one =>
                            field.SetValue(
                                one,
                                new[]
                                {
                                    new MyObjectBuilder_ProductionBlock.QueueItem
                                    {
                                        Id = MyDefinitionManager
                                            .Static.GetBlueprintDefinitions()
                                            .First(print => print.Id.SubtypeName == plate)
                                            .Id,
                                        Amount = 5,
                                        ItemId = 1,
                                    },
                                }
                            )
                    );
                continue;
            }
            int number = 0;
            foreach (object other in SyncDefaultsRoutes.Others(now, field.FieldType))
                yield return (
                    $"{field.Name} {++number}={SyncDefaultsRoutes.Show(other)}",
                    one => field.SetValue(one, other)
                );
            if (number == 0 && now != null)
                foreach (var inner in Inside(now, [field]))
                    yield return inner;
        }
        for (int i = 0; i < (block.ComponentContainer?.Components.Count ?? 0); i++)
        {
            int index = i;
            object component = block.ComponentContainer.Components[i].Component;
            foreach (
                (string what, Action<object> change) in Deep(component, component.GetType().Name, 0)
            )
                yield return (
                    what,
                    one => change(one.ComponentContainer.Components[index].Component)
                );
        }
    }

    private static IEnumerable<(string, Action<MyObjectBuilder_CubeBlock>)> Inside(
        object value,
        FieldInfo[] way
    )
    {
        foreach ((string what, Action<object> change) in Deep(value, way[0].Name, 0))
            yield return (
                what,
                one =>
                {
                    object inner = way[0].GetValue(one);
                    change(inner);
                    way[0].SetValue(one, inner);
                }
            );
    }

    /// <summary>Every simple value below an object of a builder, alone.</summary>
    private static IEnumerable<(string What, Action<object> Change)> Deep(
        object value,
        string name,
        int depth
    )
    {
        if (value == null || depth > 5)
            yield break;
        if (value is MyObjectBuilder_Inventory)
        {
            yield return (
                name + " item",
                one =>
                    ((MyObjectBuilder_Inventory)one).Items.Add(
                        new MyObjectBuilder_InventoryItem
                        {
                            Amount = 3,
                            ItemId = 77,
                            PhysicalContent = new MyObjectBuilder_Ore { SubtypeName = "Iron" },
                        }
                    )
            );
            yield break;
        }
        if (value is IList list)
        {
            for (int i = 0; i < Math.Min(list.Count, 2); i++)
            {
                int index = i;
                if (list[i] is { } item && !item.GetType().IsValueType && item is not string)
                    foreach (
                        (string what, Action<object> change) in Deep(
                            item,
                            $"{name}[{i}]",
                            depth + 1
                        )
                    )
                        yield return (what, one => change(((IList)one)[index]));
            }
            yield break;
        }
        foreach (
            FieldInfo field in value
                .GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Where(field => !field.IsInitOnly && field.Name != "EntityId")
        )
        {
            object now = field.GetValue(value);
            int number = 0;
            foreach (object other in SyncDefaultsRoutes.Others(now, field.FieldType))
                yield return (
                    $"{name}.{field.Name} {++number}={SyncDefaultsRoutes.Show(other)}",
                    one => field.SetValue(one, other)
                );
            if (number == 0 && now != null && !field.FieldType.IsValueType && now is not string)
                foreach (
                    (string what, Action<object> change) in Deep(
                        now,
                        $"{name}.{field.Name}",
                        depth + 1
                    )
                )
                    yield return (what, one => change(field.GetValue(one)));
        }
    }

    // ------------------------------------------------------------------ the fields

    private static Dictionary<string, string> Fields(MyCubeGrid grid)
    {
        MyCubeBlock block = grid.CubeBlocks.First().FatBlock;
        var found = new Dictionary<string, string>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { grid };
        Walk(block, "", found, seen, 0);
        foreach (MyComponentBase component in block.Components)
            Walk(component, component.GetType().Name, found, seen, 1);
        return found;
    }

    private static readonly Dictionary<Type, FieldInfo[]> Known = [];

    private static FieldInfo[] Of(Type type)
    {
        if (Known.TryGetValue(type, out FieldInfo[] fields))
            return fields;
        List<FieldInfo> all = [];
        for (Type at = type; at != null && at != typeof(object); at = at.BaseType)
            all.AddRange(
                at.GetFields(
                    BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
            );
        return Known[type] = [.. all];
    }

    private static void Walk(
        object value,
        string name,
        Dictionary<string, string> found,
        HashSet<object> seen,
        int depth
    )
    {
        if (depth > 4 || !seen.Add(value))
            return;
        foreach (FieldInfo field in Of(value.GetType()))
        {
            string key = name + "." + field.Name;
            if (typeof(Delegate).IsAssignableFrom(field.FieldType))
                continue;
            object now;
            try
            {
                now = field.GetValue(value);
            }
            catch (Exception)
            {
                continue;
            }
            Add(now, key, found, seen, depth);
        }
    }

    private static void Add(
        object now,
        string key,
        Dictionary<string, string> found,
        HashSet<object> seen,
        int depth
    )
    {
        switch (now)
        {
            case null:
                found[key] = "null";
                return;
            case string or StringBuilder or Enum or decimal:
                found[key] = now.ToString();
                return;
            case SyncBase sync:
                found[key] = Text(sync.GetType().GetProperty("Value")?.GetValue(sync));
                return;
            case MyDefinitionBase definition:
                found[key] = definition.Id.ToString();
                return;
            case Type
            or MemberInfo
            or Delegate
            or MyEntity
            or System.Threading.Tasks.Task
            or System.Threading.Thread:
                return;
        }
        Type type = now.GetType();
        if (type.IsPrimitive || type.IsValueType && !type.IsGenericType)
        {
            found[key] = Text(now);
            return;
        }
        if (now is IEnumerable many)
        {
            int number = 0;
            try
            {
                foreach (object one in many)
                {
                    if (++number > 20)
                        break;
                    if (one != null)
                        Add(one, $"{key}[{number}]", found, seen, depth + 1);
                }
            }
            catch (Exception)
            {
                return;
            }
            found[key] = number + " in it";
            return;
        }
        string space = type.Namespace ?? "";
        if (
            space.StartsWith("Sandbox")
            || space.StartsWith("SpaceEngineers")
            || space.StartsWith("VRage")
        )
            Walk(now, key, found, seen, depth + 1);
    }

    private static string Text(object value) =>
        value is null ? "null"
        : value is float number ? Math.Round(number, 3).ToString(CultureInfo.InvariantCulture)
        : value is double wide ? Math.Round(wide, 3).ToString(CultureInfo.InvariantCulture)
        : value.GetType() is { IsPrimitive: false, IsValueType: true } type
        && type.GetMethod("ToString", Type.EmptyTypes).DeclaringType == typeof(ValueType)
            ? string.Join(
                "/",
                type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(field => field.FieldType.IsPrimitive || field.FieldType.IsEnum)
                    .Select(field => Text(field.GetValue(value)))
            )
        : Convert.ToString(value, CultureInfo.InvariantCulture);
}
