using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Havok;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Shared.Patches;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.Components;
using VRage.Game.ObjectBuilders.Definitions.SessionComponents;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2906 / SE-3027: the Havok crash of a block placement check with an armor hull that has no vertices. Live nodes
/// died in HkWorld_GetPenetrationsShape (Havok.dll+0x50a7c4, null read) with such a hull in the query's list shape.
/// The armor branch of MyCubeGrid.TestBlockPlacementArea builds the block's hull with the static
/// MyCubeBlockCollector.AddConvexShape; PlacementHullTest swaps the hulls of its next calls for a crash-like empty
/// one, before EmptyPlacementHullPatch looks at them. On a grid turned about all three axes Havok rotates the hull's
/// -inf half extents into an infinite query AABB and reads the missing vertices: the node dies without the fix. On an
/// axis-aligned grid the AABB comes out NaN and the query finds nothing.
/// </summary>
internal static class PlacementHullRoutes
{
    public static void Register()
    {
        // POST /placement-hull-spawn?x=&y=&z=[&tilt=1] -> {grid}: a static 4x2x4 station of large armor cubes,
        // with tilt=1 turned about all three axes (yaw 30, pitch 20, roll 40 degrees)
        TestRoutes.Add(
            "POST",
            "/placement-hull-spawn",
            context =>
            {
                var at = new Vector3D(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                bool tilt = TestRoutes.Query(context, "tilt", "0") == "1";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(at, tilt)));
            }
        );
        // POST /placement-hull-test?grid=&empty=[&block=][&overlap=1][&zone=RADIUS][&bounds=valid] - see PlacementHullTest.
        TestRoutes.Add(
            "POST",
            "/placement-hull-test",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                int empty = int.Parse(TestRoutes.Query(context, "empty", "1"));
                string block = TestRoutes.Query(context, "block", "");
                bool overlap = TestRoutes.Query(context, "overlap", "0") == "1";
                float zone = float.Parse(
                    TestRoutes.Query(context, "zone", "0"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                bool validBounds = TestRoutes.Query(context, "bounds", "") == "valid";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        PlacementHullTest(grid, empty, block, overlap, zone, validBounds)
                    )
                );
            }
        );
        // GET /placement-hull-answers?grid= - see Answers.
        TestRoutes.Add(
            "GET",
            "/placement-hull-answers",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Answers(grid)));
            }
        );
        // GET /placement-hull-havok - where Havok.dll's file is mapped, to turn a crash address into Havok.dll+offset,
        // and whether the fix is applied in this process
        TestRoutes.Add(
            "GET",
            "/placement-hull-havok",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        havokBase = HavokBase(),
                        fix = EmptyPlacementHullPatch.Enabled,
                        seen = EmptyPlacementHullPatch.Seen,
                    }
                )
        );
    }

    private static object Spawn(Vector3D at, bool tilt)
    {
        MatrixD orientation = tilt
            ? MatrixD.CreateFromYawPitchRoll(
                MathHelper.ToRadians(30),
                MathHelper.ToRadians(20),
                MathHelper.ToRadians(40)
            )
            : MatrixD.Identity;
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            orientation.Forward,
            orientation.Up
        );
        builder.DisplayName = tilt ? "placement-hull-tilted" : "placement-hull-aligned";
        for (int x = 0; x < 4; x++)
        for (int y = 0; y < 2; y++)
        for (int z = 0; z < 4; z++)
        {
            var armor = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
                "LargeBlockArmorBlock"
            );
            armor.Min = new SerializableVector3I(x, y, z);
            builder.CubeBlocks.Add(armor);
        }
        MyEntity grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false)
            ?? throw new InvalidOperationException("Could not spawn the placement hull station");
        return new
        {
            grid = grid.EntityId,
            blocks = ((MyCubeGrid)grid).BlocksCount,
            tilt,
        };
    }

    private static int m_emptyBudget;
    private static float m_boundsHalfExtent;
    private static string m_injectedBounds;
    private static readonly List<HkShape> InjectedHulls = new();
    private static readonly List<object> BuiltShapes = new();
    private static bool m_hullPatches;
    private static int m_placementHits;

    private static readonly MyBlockOrientation Orientation = new(
        Base6Directions.Direction.Forward,
        Base6Directions.Direction.Up
    );

    /// <summary>The next `empty` calls of MyCubeBlockCollector.AddConvexShape get a crash-like empty hull in place of
    /// the one they built (1: the fix's second build is fine; 2: that one is empty too, so the fix falls back to a
    /// box), then an armor block's placement is checked at the grid, and once more without injection for comparison.
    /// This plugin keeps a reference of its own on every injected hull: when the fix has dropped the creator's
    /// reference exactly once the count reads 1 afterwards. The cell is the one beside the grid's corner, or with
    /// overlap the cell of one of its blocks, as when a welder checks a projected block that touches built ones.
    /// hits is the number of bodies Havok's query returned. With zone the grid sits in a spherical safe zone of that
    /// radius for the test: several live cores show Havok comparing the empty hull with a sphere.</summary>
    private static object PlacementHullTest(
        long gridId,
        int empty,
        string subtype,
        bool overlap,
        float zoneRadius,
        bool validBounds
    )
    {
        PatchOnce();
        var grid = (MyCubeGrid)MyEntities.GetEntityById(gridId);
        if (string.IsNullOrEmpty(subtype))
            subtype =
                grid.GridSizeEnum == MyCubeSize.Large
                    ? "LargeBlockArmorBlock"
                    : "SmallBlockArmorBlock";
        Vector3I at = overlap ? grid.GetBlocks().First().Position : grid.Max + Vector3I.Right;
        MyCubeBlockDefinition definition = MyDefinitionManager.Static.GetCubeBlockDefinition(
            new MyDefinitionId(typeof(MyObjectBuilder_CubeBlock), subtype)
        );
        MyEntity zone =
            zoneRadius > 0
                ? MyEntities.CreateFromObjectBuilderAndAdd(
                    new MyObjectBuilder_SafeZone
                    {
                        Enabled = true,
                        Radius = zoneRadius,
                        Shape = MySafeZoneShape.Sphere,
                        // Building stays allowed, or the check ends before it builds the hull
                        AllowedActions = MySafeZoneAction.All,
                        PersistentFlags = MyPersistentEntityFlags2.InScene,
                        PositionAndOrientation = new MyPositionAndOrientation(
                            MatrixD.CreateTranslation(grid.PositionComp.WorldAABB.Center)
                        ),
                    },
                    false
                )
                : null;
        long seen = EmptyPlacementHullPatch.Seen;
        long rebuilt = EmptyPlacementHullPatch.Rebuilt;
        long boxed = EmptyPlacementHullPatch.Boxed;
        EmptyPlacementHullPatch.LastLine = null;

        InjectedHulls.Clear();
        m_emptyBudget = empty;
        m_boundsHalfExtent = validBounds ? grid.GridSize / 2f : 0f;
        m_injectedBounds = null;
        Plugin.Log(
            $"SE-3027: placement check of {subtype} at {at} of grid {gridId} with {empty} empty hull(s) injected, fix {(EmptyPlacementHullPatch.Enabled ? "on" : "off")}"
        );
        bool free = ArmorPlacement(grid, definition, at, Orientation);
        m_emptyBudget = 0;
        int hits = m_placementHits;
        object[] shapes = BuiltShapes.ToArray();
        int[] injectedReferences = InjectedHulls.Select(hull => hull.ReferenceCount).ToArray();
        // Drop this plugin's own reference. Where nothing released the creator's one (the fix off and no Bugfixes)
        // the hull stays behind, as every hull of the game's check does
        foreach (HkShape hull in InjectedHulls)
            hull.RemoveReference();
        InjectedHulls.Clear();
        bool control = ArmorPlacement(grid, definition, at, Orientation);
        zone?.Close();

        return new
        {
            block = definition.Id.ToString(),
            topology = definition.CubeDefinition.CubeTopology.ToString(),
            cell = at.ToString(),
            cellBlock = grid.GetCubeBlock(at)?.BlockDefinition.Id.SubtypeName,
            zone = zone != null,
            free,
            control,
            hits,
            injectedBounds = m_injectedBounds,
            controlHits = m_placementHits,
            injected = injectedReferences.Length,
            injectedReferences,
            shapes,
            controlShapes = BuiltShapes.ToArray(),
            seen = EmptyPlacementHullPatch.Seen - seen,
            rebuilt = EmptyPlacementHullPatch.Rebuilt - rebuilt,
            boxed = EmptyPlacementHullPatch.Boxed - boxed,
            line = EmptyPlacementHullPatch.LastLine,
        };
    }

    /// <summary>Placement checks without an injected hull, for comparing the answers with the fix on and off: every
    /// public block of the grid's size whose check builds its hull from the cube topology (no model intersection),
    /// in four cells (beside the grid's corner, one further, diagonal to it, and a built block's cell) and three
    /// orientations, each with the grid's own body ignored (as PlacementHullTest does) and counted (a built block's
    /// cell is then taken). seen counts the empty hulls the fix caught meanwhile, which should stay 0.</summary>
    private static object Answers(long gridId)
    {
        PatchOnce();
        var grid = (MyCubeGrid)MyEntities.GetEntityById(gridId);
        Vector3I[] cells =
        {
            grid.Max + Vector3I.Right,
            grid.Max + 2 * Vector3I.Right,
            grid.Max + Vector3I.One,
            grid.GetBlocks().First().Position,
        };
        MyBlockOrientation[] orientations =
        {
            Orientation,
            new(Base6Directions.Direction.Up, Base6Directions.Direction.Backward),
            new(Base6Directions.Direction.Left, Base6Directions.Direction.Down),
        };
        long seen = EmptyPlacementHullPatch.Seen;
        var answers = new List<string>();
        int free = 0;
        foreach (
            MyCubeBlockDefinition definition in MyDefinitionManager
                .Static.GetAllDefinitions()
                .OfType<MyCubeBlockDefinition>()
                .Where(d =>
                    d.Public
                    && d.CubeSize == grid.GridSizeEnum
                    && !d.UseModelIntersection
                    && d.CubeDefinition != null
                )
                .OrderBy(d => d.Id.ToString())
        )
        foreach (Vector3I cell in cells)
        foreach (MyBlockOrientation orientation in orientations)
        foreach (bool ignoreGrid in new[] { true, false })
        {
            bool answer = ArmorPlacement(grid, definition, cell, orientation, ignoreGrid);
            if (answer)
                free++;
            answers.Add(
                $"{definition.Id.SubtypeName} {cell} {orientation.Forward}/{orientation.Up} {(ignoreGrid ? "grid ignored" : "grid counted")} {(answer ? "free" : "taken")} {m_placementHits}"
            );
        }
        return new
        {
            checks = answers.Count,
            free,
            seen = EmptyPlacementHullPatch.Seen - seen,
            answers,
        };
    }

    private static void PatchOnce()
    {
        if (m_hullPatches)
            return;
        m_hullPatches = true;
        var target = AccessTools.Method(
            typeof(MyCubeBlockCollector),
            "AddConvexShape",
            new[]
            {
                typeof(Vector3I),
                typeof(Vector3I),
                typeof(MyCubeBlockDefinition),
                typeof(MyBlockOrientation),
                typeof(float),
                typeof(List<HkShape>),
            }
        );
        var harmony = new Harmony("ClusterTestPlugin.placement-hull");
        // Around the fix's postfix: the injection runs before it, the look at the result after it
        harmony.Patch(
            target,
            postfix: new HarmonyMethod(typeof(PlacementHullRoutes), nameof(InjectHull))
            {
                priority = Priority.First,
            }
        );
        harmony.Patch(
            target,
            postfix: new HarmonyMethod(typeof(PlacementHullRoutes), nameof(SeeHulls))
            {
                priority = Priority.Last,
            }
        );
        // The check reads Havok's answer in TestPlacementAreaInternal2 and clears it afterwards
        foreach (
            System.Reflection.MethodInfo method in AccessTools
                .GetDeclaredMethods(typeof(MyCubeGrid))
                .Where(method => method.Name == "TestPlacementAreaInternal2")
        )
            harmony.Patch(
                method,
                prefix: new HarmonyMethod(typeof(PlacementHullRoutes), nameof(SeeHits))
            );
    }

    private static void SeeHits() => m_placementHits = MyCubeGrid.m_physicsBoxQueryList.Count;

    private static bool ArmorPlacement(
        MyCubeGrid grid,
        MyCubeBlockDefinition definition,
        Vector3I at,
        MyBlockOrientation orientation,
        bool ignoreGrid = true
    )
    {
        m_placementHits = -1;
        var settings = new MyGridPlacementSettings { SnapMode = SnapMode.OneFreeAxis };
        return MyCubeGrid.TestPlacementAreaCube(
            grid,
            ref settings,
            at,
            at,
            orientation,
            definition,
            0,
            ignoreGrid ? grid : null,
            false,
            true,
            true
        );
    }

    /// <summary>A convex hull as in the crashed nodes' cores: hkpConvexVerticesShape, no vertices, no planes, AABB
    /// center 0 and half extents -inf at +0x30. With boundsHalfExtent above zero the half extents are that cube's
    /// instead: still no vertices and a null vertex pointer, but bounds Havok's broadphase can use.</summary>
    private static HkShape CrashLikeEmptyHull(out IntPtr native, float boundsHalfExtent)
    {
        HkShape empty = new HkConvexVerticesShape(Array.Empty<Vector3>(), 0, false, 0.05f);
        native = (IntPtr)
            AccessTools.PropertyGetter(typeof(HkShape), "NativeObject").Invoke(empty, null);
        int extent =
            boundsHalfExtent > 0f
                ? BitConverter.SingleToInt32Bits(boundsHalfExtent)
                : unchecked((int)0xff800000);
        for (int offset = 0x30; offset < 0x40; offset += 4)
            Marshal.WriteInt32(
                native,
                offset,
                boundsHalfExtent > 0f && offset == 0x3c ? 0 : extent
            );
        return empty;
    }

    private static void InjectHull(List<HkShape> shapes)
    {
        if (m_emptyBudget <= 0 || shapes.Count == 0)
            return;
        m_emptyBudget--;
        shapes[^1].RemoveReference();
        HkShape empty = CrashLikeEmptyHull(out IntPtr native, m_boundsHalfExtent);
        empty.AddReference();
        empty.GetLocalAABB(0f, out Vector4 min, out Vector4 max);
        m_injectedBounds =
            $"hull {min} .. {max}; vertices {((HkConvexVerticesShape)empty).VertexCount}; vertex pointer {Marshal.ReadInt64(native, 0x50):x}";
        InjectedHulls.Add(empty);
        shapes[^1] = empty;
    }

    /// <summary>The shapes the placement check is about to query with. The fix's second build passes here too, into
    /// a list of its own; the check's call ends last, so its list is the one that stays.</summary>
    private static void SeeHulls(List<HkShape> shapes)
    {
        BuiltShapes.Clear();
        foreach (HkShape shape in shapes)
            BuiltShapes.Add(
                new
                {
                    type = shape.ShapeType.ToString(),
                    vertices = shape.ShapeType == HkShapeType.ConvexVertices
                        ? ((HkConvexVerticesShape)shape).VertexCount
                        : -1,
                    references = shape.ReferenceCount,
                }
            );
    }

    /// <summary>The address the start of the file Havok.dll is mapped at (a mapping's start less its file offset),
    /// from /proc/self/maps. The kernel's segfault line and the live cores give the fault as an offset from it.</summary>
    private static string HavokBase()
    {
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            if (!line.EndsWith("Havok.dll", StringComparison.OrdinalIgnoreCase))
                continue;
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            ulong start = Convert.ToUInt64(fields[0].Substring(0, fields[0].IndexOf('-')), 16);
            return $"0x{start - Convert.ToUInt64(fields[2], 16):x}";
        }
        return null;
    }
}
