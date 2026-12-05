using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// SE-2331: which staged builds may overlap each other (import.stagePlainWorkers).
///
/// A big partition's freeze is mostly the target building its entities one after another
/// (import.stageWorkers=1). One at a time is the default because an Init can reach static state of a
/// mod or a plugin that nobody has read (SE-1313). A grid is "plain" when only base-game code runs in
/// its Init: no mod game logic on the grid or on any of its block types, every block definition from
/// the base game, and no plugin's Harmony patch on the classes of its blocks or on the grid's own
/// Init path. Plain grids are built several at a time, which is the regime the game itself builds
/// them in at every world load (MyEntities.Load runs every entity's Init in a Parallel.For). Every
/// other entity keeps the one-at-a-time gate.
///
/// The check does not prove that vanilla Init is free of races between two builders; it relies on
/// world load exercising exactly that. What it keeps out is code the game's own load is not known to
/// run cleanly: mods and plugins.
/// </summary>
internal static class PlainBuild
{
    /// <summary>Classes every grid's Init runs through. A plugin patch on one of them counts only when
    /// it sits on a method of the Init path; a patch on any other class counts whatever the method.</summary>
    private static readonly HashSet<string> SharedClasses = new HashSet<string>
    {
        "MyEntity",
        "MyEntities",
        "MyEntityFactory",
        "MyCubeGrid",
        "MyCubeGridSystems",
        "MyGridPhysics",
        "MyGridShape",
        "MySlimBlock",
        "MyCubeBlock",
        "MyCubeBlockFactory",
        "MySyncedBlock",
        "MyTerminalBlock",
        "MyFunctionalBlock",
        "MyComponentContainer",
        "MyEntityComponentContainer",
    };

    private static readonly HashSet<string> InitPath = new HashSet<string>
    {
        ".ctor",
        "Init",
        "InitInternal",
        "InitComponents",
        "AddBlock",
        "AddCubeBlock",
        "AddCube",
        "AddNeighbours",
        "AddAuthorship",
        "CreateCubeBlock",
        "CreateEntity",
        "CreateSystems",
        "CreateFromObjectBuilderNoinit",
        "CallInitEntity",
        "AddScriptGameLogic",
        "RaiseEntityCreated",
        "RebuildGrid",
        "RecalcBounds",
        "RegisterInSystems",
        "BeforeBlockDeserialization",
        "AfterBlockDeserialization",
        "NotifyBlockAdded",
        "HookMultiplayer",
        "FixSkeleton",
        "UpdateShowParts",
        "Deserialize",
    };

    /// <summary>Whether a plugin patch on this method can run inside a grid's Init: any method of a
    /// block class, the Init path of the classes all grids share.</summary>
    internal static bool PatchCounts(string declaringClass, string method) =>
        !SharedClasses.Contains(declaringClass) || InitPath.Contains(method);

    private static readonly ConcurrentDictionary<(Type, string), string> s_blocks =
        new ConcurrentDictionary<(Type, string), string>();
    private static object s_blocksFor;
    private static Dictionary<Type, string> s_patched = new Dictionary<Type, string>();
    private static string s_sharedPatch;
    private static DateTime s_patchedAtUtc;
    private static readonly FieldInfo s_entityCreate = typeof(MyEntities).GetField(
        "OnEntityCreate",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public
    );

    /// <summary>
    /// Game thread, once per stage: why no build of this stage may overlap another, or null. The grid
    /// class with mod game logic, a mod or plugin listening for created entities (it is called on the
    /// builder for every block), or a plugin patch on the Init path all grids share.
    /// </summary>
    internal static string StageReason()
    {
        RefreshPatches();
        if (s_sharedPatch != null)
            return "patch " + s_sharedPatch;
        MyScriptManager scripts = MyScriptManager.Static;
        if (scripts != null && scripts.EntityScripts.ContainsKey(typeof(MyObjectBuilder_CubeGrid)))
            return "grid game logic";
        if (s_entityCreate?.GetValue(null) is Delegate created)
            foreach (Delegate listener in created.GetInvocationList())
                if (Foreign(listener.Method.Module.Assembly))
                    return "entity-created listener "
                        + listener.Method.Module.Assembly.GetName().Name;
        return null;
    }

    /// <summary>Why this entity is built one at a time, or null for a plain grid. Call StageReason first.</summary>
    internal static string Reason(MyObjectBuilder_EntityBase builder)
    {
        if (builder is not MyObjectBuilder_CubeGrid grid)
            return "not a grid";
        if (grid.CubeBlocks == null)
            return null;
        MyScriptManager scripts = MyScriptManager.Static;
        if (!ReferenceEquals(s_blocksFor, scripts))
        {
            // Another world session: other mods, other verdicts
            s_blocks.Clear();
            s_blocksFor = scripts;
        }
        foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
        {
            string reason = s_blocks.GetOrAdd(
                (block.GetType(), block.SubtypeName ?? ""),
                key => BlockReason(key.Item1, key.Item2, scripts)
            );
            if (reason != null)
                return reason;
        }
        return null;
    }

    private static string BlockReason(Type builderType, string subtype, MyScriptManager scripts)
    {
        string name = builderType.Name.Replace("MyObjectBuilder_", "") + "/" + subtype;
        if (scripts != null)
        {
            if (
                scripts.EntityScripts.ContainsKey(builderType)
                || scripts.SubEntityScripts.ContainsKey(Tuple.Create(builderType, subtype))
            )
                return "mod game logic on " + name;
        }
        if (
            !MyDefinitionManager.Static.TryGetCubeBlockDefinition(
                new MyDefinitionId(builderType, subtype),
                out MyCubeBlockDefinition definition
            )
        )
            return "no definition for " + name;
        if (definition.Context != null && !definition.Context.IsBaseGame)
            return "modded block " + name;
        Type produced;
        try
        {
            produced = MyCubeBlockFactory.GetProducedType(builderType);
        }
        catch (Exception)
        {
            return "no block class for " + name;
        }
        for (Type type = produced; type != null && type != typeof(object); type = type.BaseType)
        {
            if (Foreign(type.Assembly))
                return "plugin block class " + type.Name;
            if (s_patched.TryGetValue(type, out string patch))
                return "patch " + patch;
        }
        return null;
    }

    /// <summary>Code that does not ship with the game or with this plugin: a mod (compiled in memory)
    /// or another plugin.</summary>
    private static bool Foreign(Assembly assembly) =>
        assembly != typeof(PlainBuild).Assembly
        && assembly != typeof(MyEntities).Assembly
        && assembly != typeof(MyEntity).Assembly
        && assembly != typeof(MyObjectBuilder_CubeGrid).Assembly
        && !string.Equals(
            System.IO.Path.GetDirectoryName(Location(assembly)),
            System.IO.Path.GetDirectoryName(Location(typeof(MyEntities).Assembly)),
            StringComparison.OrdinalIgnoreCase
        );

    private static string Location(Assembly assembly)
    {
        try
        {
            return assembly.IsDynamic ? "" : assembly.Location ?? "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>The classes with a plugin patch that counts, re-read at most once a minute: plugins
    /// patch at load, but nothing stops one from patching later.</summary>
    private static void RefreshPatches()
    {
        DateTime now = DateTime.UtcNow;
        if ((now - s_patchedAtUtc).TotalSeconds < 60)
            return;
        var patched = new Dictionary<Type, string>();
        string shared = null;
        // import.stagePlainTrusted: Harmony ids of plugins whose patches were read and found safe to run on
        // several builders at once
        var trusted = new HashSet<string>(
            (ClusterConfig.Get("import.stagePlainTrusted") ?? "")
                .Split(',')
                .Select(owner => owner.Trim())
                .Where(owner => owner.Length > 0)
        );
        foreach (MethodBase method in Harmony.GetAllPatchedMethods().ToList())
        {
            Type declaring = method.DeclaringType;
            if (declaring == null || !PatchCounts(declaring.Name, method.Name))
                continue;
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null)
                continue;
            Patch foreign = info
                .Prefixes.Concat(info.Postfixes)
                .Concat(info.Transpilers)
                .Concat(info.Finalizers)
                .FirstOrDefault(patch =>
                    Foreign(patch.PatchMethod.Module.Assembly) && !trusted.Contains(patch.owner)
                );
            if (foreign == null)
                continue;
            string what = declaring.Name + "." + method.Name + " by " + foreign.owner;
            patched[declaring] = what;
            if (SharedClasses.Contains(declaring.Name))
                shared = shared == null ? what : shared + ", " + what;
        }
        bool changed =
            patched.Count != s_patched.Count
            || patched.Keys.Any(type => !s_patched.ContainsKey(type));
        s_patched = patched;
        s_sharedPatch = shared;
        s_patchedAtUtc = now;
        if (changed)
            s_blocks.Clear();
    }
}
