using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Definitions;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRage.Game;
using VRage.Game.ObjectBuilders.Definitions.SessionComponents;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2906: Havok penetration queries around a point every frame, the kind thrusters, characters, safe zones and
/// FindFreePlace run. A node crashed in HkWorld_GetPenetrationsShape while many unit shadows turned back into ghosts; a
/// rig keeps these queries running near units that flip and lose their grants. The shadows were a coincidence: the
/// crashing query was an armor block's placement check with an empty hull, which PlacementHullRoutes injects
/// (/placement-hull-test, called by this rig's shadow-storm case and by P2-PLACEMENT-HULL). The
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
    private static HkShape CrashLikeEmptyHull(out string before, out IntPtr native)
    {
        HkShape empty = new HkConvexVerticesShape(Array.Empty<Vector3>(), 0, false, 0.05f);
        native = (IntPtr)
            AccessTools.PropertyGetter(typeof(HkShape), "NativeObject").Invoke(empty, null);
        before = NativeHex(native);
        for (int offset = 0x30; offset < 0x40; offset += 4)
            Marshal.WriteInt32(native, offset, unchecked((int)0xff800000));
        return empty;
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
    /// for armor blocks, which have no such shapes: see PlacementHullRoutes.</summary>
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
