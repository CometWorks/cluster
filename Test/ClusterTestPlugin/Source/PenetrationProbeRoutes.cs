using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.Definitions.SessionComponents;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2906: Havok penetration queries around a point every frame, the kind thrusters, characters, safe zones and
/// FindFreePlace run. A node crashed in HkWorld_GetPenetrationsShape while many unit shadows turned back into ghosts; a
/// rig keeps these queries running near units that flip and lose their grants. The shadows were a coincidence: the
/// crashing query was an armor block's placement check with an empty hull, which PlacementHullTest injects. The
/// model routes inject one into a model instead, the branch EmptyModelHullPatch guards and no crash came from.
/// </summary>
internal static class PenetrationProbeRoutes
{
    private static readonly object Gate = new();
    private static Vector3D m_center;
    private static double m_radius;
    private static int m_perFrame;
    private static int m_freeEvery;
    private static int m_frame;
    private static long m_queries;
    private static long m_hits;
    private static long m_freePlaces;
    private static HkShape[] m_shapes;
    private static long m_placeGrid;
    private static int m_placeIndex;
    private static long m_placements;
    private static VRage.Game.Models.MyModel m_injected;
    private static long m_hullQueries;
    private static readonly System.Collections.Generic.List<HkBodyCollision> HullResults = new();
    private static MyCubeBlockDefinition[] m_modelBlocks;
    private static readonly Random Random = new(2906);

    public static void Register()
    {
        // POST /penetration-probe?x=&y=&z=&radius=&perFrame=&freeEvery= - perFrame sphere queries a frame at random points
        // within radius of the point, and a FindFreePlace there every freeEvery frames; perFrame=0 stops.
        TestRoutes.Add(
            "POST",
            "/penetration-probe",
            context =>
            {
                lock (Gate)
                {
                    m_center = new Vector3D(
                        TestRoutes.Double(context, "x"),
                        TestRoutes.Double(context, "y"),
                        TestRoutes.Double(context, "z")
                    );
                    m_radius = TestRoutes.Double(context, "radius");
                    m_perFrame = int.Parse(TestRoutes.Query(context, "perFrame", "20"));
                    m_freeEvery = int.Parse(TestRoutes.Query(context, "freeEvery", "10"));
                    m_placeGrid = long.Parse(TestRoutes.Query(context, "placeGrid", "0"));
                }
                Plugin.Log(
                    $"penetration-probe at {m_center} radius {m_radius} perFrame {m_perFrame} freeEvery {m_freeEvery} (SE-2906)"
                );
                TestRoutes.Json(context, 200, Status());
            }
        );
        // GET /penetration-probe - the queries run so far.
        TestRoutes.Add(
            "GET",
            "/penetration-probe",
            context => TestRoutes.Json(context, 200, Status())
        );
        // GET /model-shapes - every cube block whose placement check uses its model's collision shapes
        // (UseModelIntersection), with the convex hulls among those shapes that have no vertices.
        TestRoutes.Add(
            "GET",
            "/model-shapes",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(EmptyHulls))
        );
        // POST /model-shapes-inject - see InjectEmptyHull.
        TestRoutes.Add(
            "POST",
            "/model-shapes-inject",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(InjectEmptyHull))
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
    }

    /// <summary>Replaces the collision shapes of the first large-grid block (the size of the probe's grid) whose
    /// placement check uses them with one convex hull without vertices. The crashed nodes' queries had such a hull,
    /// but built from an armor block's cube topology, not taken from a model (SE-2906).</summary>
    private static object InjectEmptyHull()
    {
        MyCubeBlockDefinition definition = MyDefinitionManager
            .Static.GetAllDefinitions()
            .OfType<MyCubeBlockDefinition>()
            .First(d =>
                d.UseModelIntersection
                && d.Public
                && d.CubeSize == MyCubeSize.Large
                && VRage.Game.Models.MyModels.GetModelOnlyData(d.Model)?.HavokCollisionShapes
                    != null
            );
        VRage.Game.Models.MyModel model = VRage.Game.Models.MyModels.GetModelOnlyData(
            definition.Model
        );
        HkShape empty = CrashLikeEmptyHull(out string before, out IntPtr native);
        model.HavokCollisionShapes = new[] { empty };
        m_injected = model;
        Plugin.Log(
            $"SE-2906: {definition.Model} now has a single convex hull without vertices ({definition.Id})"
        );
        return new
        {
            block = definition.Id.ToString(),
            model = definition.Model,
            vertices = ((HkConvexVerticesShape)empty).VertexCount,
            shapes = model.HavokCollisionShapes.Length,
            nativeBefore = before,
            nativeAfter = NativeHex(native),
        };
    }

    /// <summary>A convex hull as in the crashed nodes' cores: hkpConvexVerticesShape, no vertices, no planes, AABB
    /// center 0 and half extents -inf at +0x30, which made the query's list shape AABB NaN. A hull built from no
    /// points here may get other bounds, so it is given the cores' ones.</summary>
    /// <remarks>With boundsHalfExtent above zero the half extents are that cube's instead of -inf: still no
    /// vertices and a null vertex pointer, but a query AABB Havok's broadphase can use, as the live queries'
    /// must have been, since Havok got as far as comparing the hull with another shape.</remarks>
    private static HkShape CrashLikeEmptyHull(
        out string before,
        out IntPtr native,
        float boundsHalfExtent = 0f
    )
    {
        HkShape empty = new HkConvexVerticesShape(Array.Empty<Vector3>(), 0, false, 0.05f);
        native = (IntPtr)
            AccessTools.PropertyGetter(typeof(HkShape), "NativeObject").Invoke(empty, null);
        before = NativeHex(native);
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

    private static int m_emptyBudget;
    private static float m_boundsHalfExtent;
    private static string m_injectedBounds;
    private static readonly System.Collections.Generic.List<HkShape> InjectedHulls = new();
    private static readonly System.Collections.Generic.List<object> BuiltShapes = new();
    private static bool m_hullPatches;

    /// <summary>SE-2906, the armor branch of the placement check: MyCubeBlockCollector.AddConvexShape builds the
    /// block's hull from its cube topology. The next `empty` calls of it get a crash-like empty hull in place of the
    /// one they built (1: the fix's second build is fine; 2: that one is empty too, so the fix falls back to a box),
    /// then an armor block's placement is checked next to the grid, and once more without injection for comparison.
    /// This plugin keeps a reference of its own on every injected hull: when the fix has dropped the creator's
    /// reference exactly once the count reads 1 afterwards, with or without Bugfixes' PlacementTestShapeLeakPatch.
    /// The cell is the one beside the grid's corner, or with overlap the cell of one of its blocks, as when a welder
    /// checks a projected block that touches built ones. hits is the number of bodies Havok's query returned: above
    /// zero the query got past the broadphase and tested the hull against a body. With zone the grid sits in a
    /// spherical safe zone of that radius for the test: in five of the live cores Havok was comparing the empty hull
    /// with a sphere of 0.14 to 300 m, and a safe zone's static phantom body is such a sphere that the placement
    /// test's collision layer does not filter out.</summary>
    private static object PlacementHullTest(
        long gridId,
        int empty,
        string subtype,
        bool overlap,
        float zoneRadius,
        bool validBounds
    )
    {
        if (!m_hullPatches)
        {
            m_hullPatches = true;
            var target = AccessTools.Method(
                typeof(Sandbox.Game.Entities.Cube.MyCubeBlockCollector),
                "AddConvexShape",
                new[]
                {
                    typeof(Vector3I),
                    typeof(Vector3I),
                    typeof(MyCubeBlockDefinition),
                    typeof(MyBlockOrientation),
                    typeof(float),
                    typeof(System.Collections.Generic.List<HkShape>),
                }
            );
            // Around the fix's postfix: the injection runs before it, the look at the result after it
            new Harmony("ClusterTestPlugin.placement-hull").Patch(
                target,
                postfix: new HarmonyMethod(typeof(PenetrationProbeRoutes), nameof(InjectHull))
                {
                    priority = Priority.First,
                }
            );
            new Harmony("ClusterTestPlugin.placement-hull").Patch(
                target,
                postfix: new HarmonyMethod(typeof(PenetrationProbeRoutes), nameof(SeeHulls))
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
                new Harmony("ClusterTestPlugin.placement-hull").Patch(
                    method,
                    prefix: new HarmonyMethod(typeof(PenetrationProbeRoutes), nameof(SeeHits))
                );
        }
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
                        AllowedActions = VRage.Game.ObjectBuilders.Components.MySafeZoneAction.All,
                        PersistentFlags = VRage.ObjectBuilders.MyPersistentEntityFlags2.InScene,
                        PositionAndOrientation = new MyPositionAndOrientation(
                            MatrixD.CreateTranslation(grid.PositionComp.WorldAABB.Center)
                        ),
                    },
                    false
                )
                : null;
        long seen = Shared.Patches.EmptyPlacementHullPatch.Seen;
        long rebuilt = Shared.Patches.EmptyPlacementHullPatch.Rebuilt;
        long boxed = Shared.Patches.EmptyPlacementHullPatch.Boxed;
        Shared.Patches.EmptyPlacementHullPatch.LastLine = null;

        InjectedHulls.Clear();
        m_emptyBudget = empty;
        m_boundsHalfExtent = validBounds ? grid.GridSize / 2f : 0f;
        m_injectedBounds = null;
        bool free = ArmorPlacement(grid, definition, at);
        m_emptyBudget = 0;
        int hits = m_placementHits;
        object[] shapes = BuiltShapes.ToArray();
        int[] injectedReferences = InjectedHulls.Select(hull => hull.ReferenceCount).ToArray();
        // Drop this plugin's own reference. Where nothing released the creator's one (the fix off and no Bugfixes)
        // the hull stays behind, as every hull of the game's check does
        foreach (HkShape hull in InjectedHulls)
            hull.RemoveReference();
        InjectedHulls.Clear();
        bool control = ArmorPlacement(grid, definition, at);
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
            seen = Shared.Patches.EmptyPlacementHullPatch.Seen - seen,
            rebuilt = Shared.Patches.EmptyPlacementHullPatch.Rebuilt - rebuilt,
            boxed = Shared.Patches.EmptyPlacementHullPatch.Boxed - boxed,
            line = Shared.Patches.EmptyPlacementHullPatch.LastLine,
        };
    }

    private static int m_placementHits;

    private static void SeeHits() => m_placementHits = MyCubeGrid.m_physicsBoxQueryList.Count;

    private static bool ArmorPlacement(
        MyCubeGrid grid,
        MyCubeBlockDefinition definition,
        Vector3I at
    )
    {
        m_placementHits = -1;
        var settings = new MyGridPlacementSettings { SnapMode = SnapMode.OneFreeAxis };
        return MyCubeGrid.TestPlacementAreaCube(
            grid,
            ref settings,
            at,
            at,
            new MyBlockOrientation(Base6Directions.Direction.Forward, Base6Directions.Direction.Up),
            definition,
            0,
            grid,
            false,
            true,
            true
        );
    }

    private static void InjectHull(System.Collections.Generic.List<HkShape> shapes)
    {
        if (m_emptyBudget <= 0 || shapes.Count == 0)
            return;
        m_emptyBudget--;
        shapes[^1].RemoveReference();
        HkShape empty = CrashLikeEmptyHull(out _, out IntPtr native, m_boundsHalfExtent);
        empty.AddReference();
        // The bounds Havok reports for the hull, and for a list shape of it as the placement check builds
        // (policy None: the list's reference on the hull goes with the list)
        empty.GetLocalAABB(0f, out Vector4 min, out Vector4 max);
        var list = new HkListShape(new[] { empty }, 1, HkReferencePolicy.None);
        list.Base.GetLocalAABB(0f, out Vector4 listMin, out Vector4 listMax);
        list.Base.RemoveReference();
        m_injectedBounds =
            $"hull {min} .. {max}; list {listMin} .. {listMax}; vertices {((HkConvexVerticesShape)empty).VertexCount}; vertex pointer {Marshal.ReadInt64(native, 0x50):x}";
        InjectedHulls.Add(empty);
        shapes[^1] = empty;
    }

    /// <summary>The shapes the placement check is about to query with. The fix's second build passes here too, into
    /// a list of its own; the check's call ends last, so its list is the one that stays.</summary>
    private static void SeeHulls(System.Collections.Generic.List<HkShape> shapes)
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

    private static string NativeHex(IntPtr native) =>
        string.Join(
            " ",
            Enumerable.Range(0, 16).Select(i => Marshal.ReadInt64(native, i * 8).ToString("x16"))
        );

    private static object EmptyHulls()
    {
        int checkedBlocks = 0;
        var empty = new System.Collections.Generic.List<object>();
        foreach (
            MyCubeBlockDefinition definition in MyDefinitionManager
                .Static.GetAllDefinitions()
                .OfType<MyCubeBlockDefinition>()
        )
        {
            if (!definition.UseModelIntersection || string.IsNullOrEmpty(definition.Model))
                continue;
            checkedBlocks++;
            HkShape[] shapes = VRage
                .Game.Models.MyModels.GetModelOnlyData(definition.Model)
                ?.HavokCollisionShapes;
            if (shapes == null)
                continue;
            for (int i = 0; i < shapes.Length; i++)
                if (
                    shapes[i].ShapeType == HkShapeType.ConvexVertices
                    && ((HkConvexVerticesShape)shapes[i]).VertexCount == 0
                )
                    empty.Add(
                        new
                        {
                            block = definition.Id.ToString(),
                            model = definition.Model,
                            shape = i,
                            shapes = shapes.Length,
                        }
                    );
        }
        return new { checkedBlocks, empty };
    }

    private static object Status() =>
        new
        {
            perFrame = m_perFrame,
            queries = Interlocked.Read(ref m_queries),
            hits = Interlocked.Read(ref m_hits),
            freePlaces = Interlocked.Read(ref m_freePlaces),
            placements = Interlocked.Read(ref m_placements),
            hullQueries = Interlocked.Read(ref m_hullQueries),
            injectedShapes = m_injected == null ? -1 : m_injected.HavokCollisionShapes?.Length ?? 0,
        };

    /// <summary>Game thread, every frame.</summary>
    public static void Update()
    {
        int perFrame;
        Vector3D center;
        double radius;
        int freeEvery;
        long placeGrid;
        lock (Gate)
        {
            placeGrid = m_placeGrid;
            perFrame = m_perFrame;
            center = m_center;
            radius = m_radius;
            freeEvery = m_freeEvery;
        }
        if (perFrame <= 0)
            return;
        m_shapes ??= new HkShape[]
        {
            new HkSphereShape(2f),
            new HkSphereShape(8f),
            new HkSphereShape(25f),
            new HkBoxShape(new Vector3(5f, 3f, 12f)),
        };
        Quaternion rotation = Quaternion.Identity;
        for (int i = 0; i < perFrame; i++)
        {
            Vector3D at = center + Random.NextDouble() * radius * RandomDirection();
            if (MyEntities.IsShapePenetrating(m_shapes[i % m_shapes.Length], ref at, ref rotation))
                Interlocked.Increment(ref m_hits);
            Interlocked.Increment(ref m_queries);
        }
        if (freeEvery > 0 && ++m_frame % freeEvery == 0)
        {
            MyEntities.FindFreePlace(
                center + Random.NextDouble() * radius * RandomDirection(),
                10f
            );
            Interlocked.Increment(ref m_freePlaces);
        }
        if (placeGrid != 0 && MyEntities.GetEntityById(placeGrid) is MyCubeGrid grid)
        {
            TestPlacement(grid);
            // The same Havok query as a model-intersection placement check, with the injected model's shapes
            if (m_injected?.HavokCollisionShapes is { Length: > 0 } hulls)
            {
                var list = new HkListShape(hulls, hulls.Length, HkReferencePolicy.None);
                Vector3D at = grid.PositionComp.WorldAABB.Center;
                HullResults.Clear();
                MyPhysics.GetPenetrationsShape(list.Base, ref at, ref rotation, HullResults, 7);
                list.Base.RemoveReference();
                Interlocked.Increment(ref m_hullQueries);
            }
        }
    }

    /// <summary>A projected block's placement check next to the grid, as a welder's or the shipyard's, for the next
    /// block whose check uses its model's collision shapes. The crashes of SE-2906 came through the same call, but
    /// for armor blocks, which have no such shapes: see PlacementHullTest.</summary>
    private static void TestPlacement(MyCubeGrid grid)
    {
        m_modelBlocks ??= MyDefinitionManager
            .Static.GetAllDefinitions()
            .OfType<MyCubeBlockDefinition>()
            .Where(definition => definition.UseModelIntersection && definition.Public)
            .ToArray();
        for (int tries = 0; tries < m_modelBlocks.Length; tries++)
        {
            MyCubeBlockDefinition definition = m_modelBlocks[m_placeIndex++ % m_modelBlocks.Length];
            if (definition.CubeSize != grid.GridSizeEnum)
                continue;
            Vector3I min = grid.Max + Vector3I.Right;
            Vector3I max = min + definition.Size - Vector3I.One;
            var settings = new MyGridPlacementSettings { SnapMode = SnapMode.OneFreeAxis };
            MyCubeGrid.TestPlacementAreaCube(
                grid,
                ref settings,
                min,
                max,
                new MyBlockOrientation(
                    Base6Directions.Direction.Forward,
                    Base6Directions.Direction.Up
                ),
                definition,
                0,
                grid,
                false,
                true,
                true
            );
            Interlocked.Increment(ref m_placements);
            return;
        }
    }

    private static Vector3D RandomDirection()
    {
        Vector3D direction = new(
            Random.NextDouble() * 2 - 1,
            Random.NextDouble() * 2 - 1,
            Random.NextDouble() * 2 - 1
        );
        return direction.LengthSquared() < 1e-6 ? Vector3D.Forward : Vector3D.Normalize(direction);
    }
}
