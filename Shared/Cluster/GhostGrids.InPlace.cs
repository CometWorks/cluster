using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Havok;
using ObjectBuilders.SafeZone;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.Entity.EntityComponents.Interfaces;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Serialization;
using VRage.Sync;

namespace ClusterPlugin;

/// <summary>
/// SE-3168 (<c>flip.keepParts</c>): a unit starts from its shadow grid by grid. SE-2916 took over a unit in place only when it
/// was one grid without a pilot and without a mod's logic, so nearly every player's ship was built again at the end marker,
/// 24,000 blocks in one frame. Now
/// - rotors, hinges and wheels attach once all grids of the unit are in the world (<see cref="AttachTops"/>);
/// - connectors dock again at a grid that was built again (<see cref="DockAgain"/>);
/// - the pilot sits down in the seat that is there (<see cref="Seat"/>);
/// - a mod's logic starts anew on the entity it is on, from the unit's state, as after a build (<see cref="NewLogic"/>);
/// - a grid that can't be kept (<see cref="PartCause"/>) is built again alone.
/// </summary>
internal static partial class GhostGrids
{
    private static bool KeepParts => KeptView.Enabled && ClusterConfig.GetBool("flip.keepParts");

    /// <summary>Why this grid of the unit is built again at the start, null when its shadow's entity stays.</summary>
    private static string PartCause(long unit, MyObjectBuilder_CubeGrid builder)
    {
        if (
            !Ghosts.TryGetValue(builder.EntityId, out Ghost ghost)
            || ghost.Unit != unit
            || ghost.Built != Detail.Full
            || ghost.Entity is not { MarkedForClose: false } grid
            || grid.EntityId != builder.EntityId
        )
            return "no shadow entity";
        if (IsHeld(grid))
            return null;
        // SE-3358: every cause, so that the log says what else would have to follow in place.
        List<string> causes = new();
        if (ghost.Stale != null)
            causes.Add("outdated, " + ghost.Stale);
        if (grid.BlocksCount != builder.CubeBlocks.Count)
            causes.Add("block count");
        foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
            switch (block)
            {
                case MyObjectBuilder_SafeZoneBlock when ghost.Ran || !StartsOverFrames:
                    causes.Add("safe zone block");
                    break;
                // Its parts have a constraint of their own, which goes with the ghost's body.
                // One that never ran makes them in its first update, as a new one does.
                case MyObjectBuilder_PistonBase when ghost.Ran || !StartsOverFrames:
                    causes.Add("piston");
                    break;
                case MyObjectBuilder_LandingGear { IsLocked: true }
                    when !StartsOverFrames
                        || MyEntities.GetEntityById(block.EntityId) is not MyLandingGear gear
                        || !LandingGearRelock.Pending(gear):
                    causes.Add("landing gear locked");
                    break;
                case MyObjectBuilder_ShipConnector { Connected: true }:
                    causes.Add("connector connected");
                    break;
            }
        foreach (MyEntity entity in Tree(grid))
            if (
                ModLogic(entity.GameLogic) is { } type
                && !Renewable(entity, entity == grid || entity is MyCubeBlock)
            )
                causes.Add("mod logic " + type);
        return causes.Count == 0 ? null : string.Join(" + ", causes.Distinct());
    }

    // ------------------------------------------------------------------ a mod's logic

    private static readonly Dictionary<Type, bool> SyncedLogic = new();

    private static IEnumerable<MyGameLogicComponent> Parts(MyGameLogicComponent logic) =>
        logic is MyCompositeGameLogicComponent
        && CompositeLogic?.GetValue(logic) is System.Collections.IEnumerable parts
            ? parts.OfType<MyGameLogicComponent>()
            : [logic];

    /// <summary>A mod's logic can start anew on the entity when all of it is the mods' and none has values that the game
    /// syncs: those are numbered by entity, and the clients have the numbers of the first ones.</summary>
    private static bool Renewable(MyEntity entity, bool hasBuilder) =>
        hasBuilder
        && Parts(entity.GameLogic).All(part => ModLogic(part) != null && !Synced(part.GetType()));

    private static bool Synced(Type type)
    {
        if (SyncedLogic.TryGetValue(type, out bool synced))
            return synced;
        for (Type at = type; at != null && !synced; at = at.BaseType)
            synced = at.GetFields(
                    BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
                .Any(field => typeof(SyncBase).IsAssignableFrom(field.FieldType));
        return SyncedLogic[type] = synced;
    }

    /// <summary>
    /// Game thread: each mod's logic on the shadow ends as when its entity closes, and <see cref="NewLogic"/> starts another
    /// from the unit's state. Mods read their state when they start and keep it in memory, and that memory is as old as the
    /// shadow. What a mod keeps per grid elsewhere goes with the old logic, so all of a unit's end before the first new one.
    /// Returns the entities that had one.
    /// </summary>
    private static List<MyEntity> EndLogic(MyCubeGrid grid)
    {
        // Its logic has that state and never ran.
        if (IsHeld(grid))
            return new();
        List<MyEntity> ended = Tree(grid)
            .Where(entity => ModLogic(entity.GameLogic) != null)
            .ToList();
        HashSet<object> old = ended
            .SelectMany(entity => Parts(entity.GameLogic))
            .ToHashSet<object>();
        foreach (MyEntity entity in ended)
        {
            MyGameLogicComponent logic = entity.GameLogic;
            logic.OnRemovedFromScene();
            ((IMyGameLogicComponent)logic).UnregisterForUpdate();
            logic.MarkForClose();
            ((IMyGameLogicComponent)logic).Close();
        }
        if (ended.Count > 0)
            foreach (MyEntity entity in ended.Append(grid).Distinct())
                DropHandlers(entity, old);
        return ended;
    }

    /// <summary>Game thread, the grid has its final pose: the mods' logic of <paramref name="ended"/> starts from
    /// <paramref name="builder"/>, made as the game makes it with the entity.</summary>
    private static void NewLogic(
        MyCubeGrid grid,
        MyObjectBuilder_CubeGrid builder,
        List<MyEntity> ended
    )
    {
        if (ended.Count == 0)
            return;
        Dictionary<long, MyObjectBuilder_CubeBlock> blocks = builder
            .CubeBlocks.Where(block => block.EntityId != 0)
            .ToDictionary(block => block.EntityId);
        foreach (MyEntity entity in ended)
        {
            MyObjectBuilder_Base saved = entity == grid ? builder : blocks[entity.EntityId];
            MyEntityFactory.AddScriptGameLogic(entity, saved.TypeId, saved.SubtypeName);
            // As in MyEntity: a logic starts before its entity is in the scene. The updates it asks for are registered
            // once, after that; in the scene it would register them itself, and then run twice in every frame.
            entity.InScene = false;
            try
            {
                // The game gives a block's logic no builder (MyCubeBlock.Init).
                entity.GameLogic.Init(saved as MyObjectBuilder_EntityBase);
            }
            finally
            {
                entity.InScene = true;
            }
            ((IMyGameLogicComponent)entity.GameLogic).RegisterForUpdate();
            entity.GameLogic.OnAddedToScene();
        }
    }

    /// <summary>Where a terminal block keeps its custom data (MyTerminalBlock), which is no mod's state.</summary>
    private static readonly Guid CustomDataKey = new("74DE02B3-27F9-4960-B1C4-27351F2B06D1");

    /// <summary>The keys of the values that mods stored in the grid or in one of its blocks and that differ between two states
    /// (<paramref name="old"/> and <paramref name="next"/> have the same blocks), null when none does. A mod that keeps a table of
    /// grids or blocks (MES) read the old value when it saw the shadow, and would go on with it and write it
    /// back: the grid is built again, and the mod reads the new one. <see cref="FollowLiveStorage"/> goes first.</summary>
    internal static string StorageChange(
        MyObjectBuilder_CubeGrid old,
        MyObjectBuilder_CubeGrid next
    )
    {
        HashSet<Guid> changed = new();
        Compare(old.ComponentContainer, next.ComponentContainer);
        for (int i = 0; i < old.CubeBlocks.Count; i++)
            Compare(old.CubeBlocks[i].ComponentContainer, next.CubeBlocks[i].ComponentContainer);
        return changed.Count == 0 ? null : string.Join(", ", changed);

        void Compare(MyObjectBuilder_ComponentContainer a, MyObjectBuilder_ComponentContainer b)
        {
            Dictionary<Guid, string> was = StorageOf(a),
                now = StorageOf(b);
            if (was.Count == 0 && now.Count == 0)
                return;
            foreach (Guid key in was.Keys.Union(now.Keys))
                if (
                    key != CustomDataKey
                    && was.GetValueOrDefault(key) != now.GetValueOrDefault(key)
                )
                    changed.Add(key);
        }
    }

    /// <summary>SE-3074: the values of <c>flip.liveStorageKeys</c> in the grid and its blocks count as unchanged:
    /// <paramref name="old"/> gets those of <paramref name="next"/> (both have the same blocks). Their plugins read them from
    /// the entity each time, so the shadow takes them in place (<see cref="SetStorage(MyCubeGrid, MyObjectBuilder_CubeGrid)"/>).
    /// SE-3335: so does ToolCore's value, which its tools read again at the start (<see cref="RereadTools"/>). SE-3358: and a
    /// bot ship's last use, which this plugin keeps by grid.</summary>
    /// <returns>Whether one differed.</returns>
    internal static bool FollowLiveStorage(
        MyObjectBuilder_CubeGrid old,
        MyObjectBuilder_CubeGrid next
    )
    {
        HashSet<Guid> live = ClusterConfig
            .Get("flip.liveStorageKeys")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Guid.Parse)
            .Append(ToolCoreKey)
            .Append(BotShipCleaner.Key)
            .ToHashSet();
        bool any = Follow(ref old.ComponentContainer, next.ComponentContainer);
        for (int i = 0; i < old.CubeBlocks.Count; i++)
            any |= Follow(
                ref old.CubeBlocks[i].ComponentContainer,
                next.CubeBlocks[i].ComponentContainer
            );
        return any;

        bool Follow(
            ref MyObjectBuilder_ComponentContainer container,
            MyObjectBuilder_ComponentContainer from
        )
        {
            Dictionary<Guid, string> was = StorageOf(container),
                now = StorageOf(from);
            // A tool can't read a value that went: the grid is built again.
            bool Follows(Guid key) =>
                live.Contains(key) && (key != ToolCoreKey || now.ContainsKey(key));
            if (
                live.All(key =>
                    !Follows(key) || was.GetValueOrDefault(key) == now.GetValueOrDefault(key)
                )
            )
                return false;
            // In the order of the next state, which the comparison goes by.
            var values = new SerializableDictionary<Guid, string>();
            foreach (Guid key in now.Keys.Union(was.Keys))
                if ((Follows(key) ? now : was).TryGetValue(key, out string value))
                    values[key] = value;
            // Without a value there is no component, and without a component no container.
            int at = from?.Components.FindIndex(IsStorage) ?? -1;
            container ??= new MyObjectBuilder_ComponentContainer();
            int had = container.Components.FindIndex(IsStorage);
            if (had >= 0 && at < 0 && values.Dictionary.Count == 0)
                container.Components.RemoveAt(had);
            else if (had >= 0)
                ((MyObjectBuilder_ModStorageComponent)container.Components[had].Component).Storage =
                    values;
            else
                container.Components.Insert(
                    Math.Min(at, container.Components.Count),
                    new()
                    {
                        TypeId = from.Components[at].TypeId,
                        Component = new MyObjectBuilder_ModStorageComponent { Storage = values },
                    }
                );
            if (from == null && container.Components.Count == 0)
                container = null;
            return true;
        }

        static bool IsStorage(MyObjectBuilder_ComponentContainer.ComponentData data) =>
            data.Component is MyObjectBuilder_ModStorageComponent;
    }

    private static readonly Dictionary<Guid, string> NoStorage = new();

    private static Dictionary<Guid, string> StorageOf(
        MyObjectBuilder_ComponentContainer container
    ) =>
        container
            ?.Components?.Select(data => data.Component)
            .OfType<MyObjectBuilder_ModStorageComponent>()
            .FirstOrDefault()
            ?.Storage?.Dictionary
        ?? NoStorage;

    /// <summary>What the mods stored in the grid and its blocks, custom data too, is the unit's. A mod's logic that ran on the
    /// shadow may have written its own.</summary>
    internal static void SetStorage(MyCubeGrid grid, MyObjectBuilder_CubeGrid builder)
    {
        SetStorage(grid, builder.ComponentContainer);
        BotShipCleaner.Initialized(grid, builder);
        foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
            if (block.EntityId != 0 && MyEntities.GetEntityById(block.EntityId) is { } entity)
                SetStorage(entity, block.ComponentContainer);
    }

    private static void SetStorage(MyEntity entity, MyObjectBuilder_ComponentContainer container)
    {
        Dictionary<Guid, string> saved = StorageOf(container);
        var storage = entity.Storage as MyModStorageComponent;
        if (
            (storage?.Storage.Count ?? 0) == saved.Count
            && saved.All(pair =>
                storage.TryGetValue(pair.Key, out string value) && value == pair.Value
            )
        )
            return;
        if (storage == null)
            entity.Storage = storage = new MyModStorageComponent();
        storage.m_storageData = new Dictionary<Guid, string>(saved);
    }

    private static readonly Guid ToolCoreKey = new(ImportRoundTrip.ToolCoreCompDataKey);

    /// <summary>SE-3335: ToolCore's tools take their stored state (active, mode, targets, color) from the grid's blocks
    /// again, as on a grid just built. They keep it in memory and write it back at each save. Throws when ToolCore has
    /// changed: the grid is built again.</summary>
    private static void RereadTools(MyObjectBuilder_CubeGrid builder)
    {
        foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
            if (
                block.EntityId != 0
                && StorageOf(block.ComponentContainer).ContainsKey(ToolCoreKey)
                && MyEntities.GetEntityById(block.EntityId) is { } entity
            )
                foreach (MyComponentBase component in entity.Components)
                    if (component.GetType().FullName == "ToolCore.Comp.ToolComp")
                        RereadTool(component);
    }

    internal static void RereadTool(object tool)
    {
        const BindingFlags Any =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type type = tool.GetType();
        FieldInfo ready = type.GetField("FullInit", Any),
            powered = type.GetField("Powered", Any);
        MethodInfo read = type.GetMethod("StorageInit", Any, Type.EmptyTypes);
        if (ready == null || powered == null || read == null)
            throw new MissingMemberException(type.FullName, "FullInit, Powered or StorageInit");
        // Before its first update it hasn't read anything yet, and will.
        if (!(bool)ready.GetValue(tool))
            return;
        // A tool without power refuses to be active, and a shadow has none. A new tool counts as powered until it looks.
        powered.SetValue(tool, true);
        read.Invoke(tool, null);
    }

    private static readonly Dictionary<Type, FieldInfo[]> HandlerFields = new();

    /// <summary>The handlers that the ended logic left on the entity. With the entity closed they would never have been called
    /// again.</summary>
    private static void DropHandlers(MyEntity entity, HashSet<object> old)
    {
        Type type = entity.GetType();
        if (!HandlerFields.TryGetValue(type, out FieldInfo[] fields))
        {
            List<FieldInfo> found = new();
            for (Type at = type; at != null && at != typeof(object); at = at.BaseType)
                found.AddRange(
                    at.GetFields(
                            BindingFlags.Instance
                                | BindingFlags.Public
                                | BindingFlags.NonPublic
                                | BindingFlags.DeclaredOnly
                        )
                        .Where(field => typeof(Delegate).IsAssignableFrom(field.FieldType))
                );
            HandlerFields[type] = fields = found.ToArray();
        }
        foreach (FieldInfo field in fields)
        {
            if (field.GetValue(entity) is not Delegate handlers)
                continue;
            Delegate left = Without(handlers, old);
            if (!ReferenceEquals(left, handlers))
                field.SetValue(entity, left);
        }
    }

    /// <summary>The handlers whose object is none of <paramref name="old"/>, null when none is left.</summary>
    internal static Delegate Without(Delegate handlers, HashSet<object> old)
    {
        Delegate[] all = handlers.GetInvocationList();
        Delegate[] left = all.Where(handler => !IsOf(handler.Target, old)).ToArray();
        return left.Length == all.Length ? handlers : Delegate.Combine(left);
    }

    /// <summary>The object is one of <paramref name="old"/>, or what the compiler made for a lambda of one.</summary>
    private static bool IsOf(object target, HashSet<object> old)
    {
        if (target == null)
            return false;
        if (old.Contains(target))
            return true;
        Type type = target.GetType();
        return type.DeclaringType != null
            && type.Name[0] == '<'
            && type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(field =>
                    !field.FieldType.IsValueType
                    && field.GetValue(target) is { } value
                    && old.Contains(value)
                );
    }

    // ------------------------------------------------------------------ the start

    /// <summary>
    /// Game thread, the end marker, with <c>flip.keepParts</c>: the unit's simulated grids, each the shadow's entity or, where
    /// that can't be kept, built from <paramref name="builders"/> alone. False, with nothing changed, when none can be kept.
    /// </summary>
    private static bool StartInParts(
        ShadowUnit shadow,
        MyObjectBuilder_CubeGrid[] builders,
        HashSet<long> steady,
        string from = "its shadow at the end marker, in place"
    )
    {
        long started = Stopwatch.GetTimestamp();
        long unit = shadow.Unit;
        List<(Ghost Ghost, MyObjectBuilder_CubeGrid Builder, List<MyEntity> Ended)> kept = new();
        List<(MyObjectBuilder_CubeGrid Builder, string Cause)> anew = new();
        foreach (MyObjectBuilder_CubeGrid builder in builders)
            if (PartCause(unit, builder) is { } cause)
                anew.Add((builder, cause));
            else
                kept.Add((Ghosts[builder.EntityId], builder, null));
        foreach ((MyObjectBuilder_CubeGrid builder, string cause) in anew)
            NoteRebuilt(unit, builder, cause);
        if (kept.Count == 0)
            return false;

        // SE-1976 on units: the seated bodies keep the helmet their builder carries.
        CharacterRegistryService.NoteHandedOver(Pilots(builders));
        // SE-3032: a puppet in a seat is no pilot of the simulated grid.
        GhostCharacters.ClearSeats(
            builders
                .Select(builder => MyEntities.GetEntityById(builder.EntityId))
                .Where(entity => entity != null)
                .ToList()
        );
        for (int i = kept.Count - 1; i >= 0; i--)
        {
            (Ghost ghost, MyObjectBuilder_CubeGrid builder, _) = kept[i];
            try
            {
                kept[i] = (ghost, builder, EndLogic(ghost.Entity));
            }
            catch (Exception exception)
            {
                Refuse(i, exception);
            }
        }
        Undock(anew.Select(part => part.Builder));
        CloseShadows(unit, anew.Select(part => part.Builder));
        for (int i = kept.Count - 1; i >= 0; i--)
        {
            (Ghost ghost, MyObjectBuilder_CubeGrid builder, List<MyEntity> ended) = kept[i];
            MoveTo(ghost.Entity, builder);
            SetStorage(ghost.Entity, builder);
            try
            {
                if (IsHeld(ghost.Entity) && UnitFaults.Take(ref UnitFaults.FailLogic))
                    throw new InvalidOperationException("test fault");
                NewLogic(ghost.Entity, builder, ended);
                RereadTools(builder);
            }
            catch (Exception exception)
            {
                Refuse(i, exception);
                Undock([builder]);
                CloseShadows(unit, [builder]);
            }
        }

        // A held grid was built for this start, only some frames earlier.
        MyCubeGrid[] held = kept.Select(part => part.Ghost.Entity).Where(IsHeld).ToArray();
        List<MyEntity> created = Create(unit, anew.Select(part => part.Builder));
        SimulateKept(
            unit,
            kept.Select(part => part.Ghost).ToList(),
            kept.Select(part => part.Builder).ToArray(),
            shadow.Stamp,
            steady,
            (created, builders)
        );
        Interlocked.Add(ref m_keptStarts, kept.Count - held.Length);
        AddCost(ref m_startTicks, ref m_startMaxTicks, started);
        Log(
            "unit "
                + unit
                + " simulated here from "
                + from
                + " (stamp "
                + shadow.Stamp
                + ", "
                + (kept.Count - held.Length)
                + " of "
                + builders.Length
                + " grids with "
                + kept.Select(part => part.Ghost.Entity).Except(held).Sum(grid => grid.BlocksCount)
                + " blocks, "
                + (created.Count + held.Length)
                + " built again with "
                + created.OfType<MyCubeGrid>().Concat(held).Sum(grid => grid.BlocksCount)
                + " blocks, "
                + kept.Sum(part => part.Ended.Count)
                + " mod logics started anew, "
                + shadow.DecodeMs.ToString("0")
                + " + "
                + (Us(Stopwatch.GetTimestamp() - started) / 1000).ToString("0")
                + " ms)"
        );
        return true;

        // A mod's logic that throws where it ends or starts: that grid is built again.
        void Refuse(int i, Exception exception)
        {
            MyObjectBuilder_CubeGrid builder = kept[i].Builder;
            kept.RemoveAt(i);
            anew.Add((builder, "mod logic failed"));
            NoteRebuilt(unit, builder, "mod logic failed");
            Log(
                "unit " + unit + ": mod logic of grid " + builder.EntityId + " failed: " + exception
            );
        }
    }

    private static void NoteRebuilt(long unit, MyObjectBuilder_CubeGrid builder, string cause)
    {
        lock (RebuiltStarts)
            RebuiltStarts[cause] = RebuiltStarts.TryGetValue(cause, out int n) ? n + 1 : 1;
        Log(
            "unit "
                + unit
                + ": grid "
                + builder.EntityId
                + " with "
                + builder.CubeBlocks.Count
                + " blocks is built again from its shadow: "
                + cause
        );
    }

    // ------------------------------------------------------------------ subgrids and pilots

    /// <summary>Game thread, all grids of the unit are in the world: every rotor, hinge and wheel holds its top again. A ghost
    /// can't attach one, and forgets it when the other grid was not there yet. A piston built just now is left out: it loads
    /// its moving parts in its first update and attaches its top right after that. One block that fails costs the others and
    /// the rest of the start nothing: the game tries it again.</summary>
    private static void AttachTops(
        IEnumerable<MyEntity> entities,
        MyObjectBuilder_CubeGrid[] builders
    )
    {
        Dictionary<long, long?> tops = builders
            .SelectMany(grid => grid.CubeBlocks)
            .OfType<MyObjectBuilder_MechanicalConnectionBlock>()
            .ToDictionary(block => block.EntityId, block => block.TopBlockId);
        if (tops.Count == 0)
            return;
        foreach (MyCubeGrid grid in entities.OfType<MyCubeGrid>())
        foreach (
            MyMechanicalConnectionBlockBase block in grid.GetFatBlocks<MyMechanicalConnectionBlockBase>()
        )
        {
            if (!tops.TryGetValue(block.EntityId, out long? top) || top is null or 0)
                continue;
            try
            {
                if (block.m_connectionState.Value.TopBlockId != top)
                    block.m_connectionState.Value = new MyMechanicalConnectionBlockBase.State
                    {
                        TopBlockId = top,
                    };
                if (block is MyPistonBase { Subpart3: null })
                    continue;
                block.UpdateAttachState();
            }
            catch (Exception exception)
            {
                block.UpdateAttach = true;
                block.NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
                Log(
                    "grid "
                        + grid.EntityId
                        + ": "
                        + block.GetType().Name
                        + " "
                        + block.EntityId
                        + " did not attach its top: "
                        + exception
                );
            }
        }
    }

    /// <summary>SE-3343, game thread, before the shadows of these grids close: their connectors let go of the ones they hold,
    /// which can be on a grid that is kept. A node that had the unit before has the connectors as they were docked then, but the
    /// constraint left the world with the bodies, and the game can't detach that ("Unable to detach Ship connector"). The kept
    /// one would go on holding the closed one.</summary>
    private static void Undock(IEnumerable<MyObjectBuilder_CubeGrid> grids)
    {
        foreach (
            MyShipConnector block in grids
                .Select(grid => MyEntities.GetEntityById(grid.EntityId))
                .OfType<MyCubeGrid>()
                .SelectMany(grid => grid.GetFatBlocks<MyShipConnector>())
        )
        {
            if (block.m_other is not { } other)
                continue;
            Try(block, () => block.Detach(synchronize: false));
            // The game breaks the links under the id of one of the two. They are under the other's when that one connected.
            if (block.m_other == other)
                LetGo(block, other);
            DropLinks(block, other);
            DropLinks(other, block);
        }
    }

    /// <summary>What <c>Detach</c> leaves when the constraint is no longer in the world, or when it threw.</summary>
    private static void LetGo(MyShipConnector block, MyShipConnector other)
    {
        HkConstraint constraint = block.m_constraint;
        foreach (MyShipConnector half in new[] { block, other })
        {
            if (constraint != null)
                Try(half, () => half.CubeGrid.Physics?.RemoveConstraint(constraint));
            half.m_detaching = false;
            half.m_hasConstraint = false;
            half.m_welded = false;
            Try(half, () => half.Connected = false);
            Try(half, half.UnsetConstraint);
            half.m_other = null;
        }
        Try(block, () => constraint?.Dispose());
    }

    /// <summary>SE-3407: <c>MyShipConnector.RemoveLinks</c>, but a step that throws doesn't keep the others from being done.
    /// A link that isn't there is no error.</summary>
    private static void DropLinks(MyShipConnector from, MyShipConnector to)
    {
        MyCubeGrid grid = from.CubeGrid,
            linked = to.CubeGrid;
        Try(from, () => from.m_attachableConveyorEndpoint.Detach(to.m_attachableConveyorEndpoint));
        if (grid != linked)
        {
            foreach (
                GridLinkTypeEnum type in new[]
                {
                    GridLinkTypeEnum.Logical,
                    GridLinkTypeEnum.Physical,
                    GridLinkTypeEnum.Electrical,
                }
            )
                Try(from, () => from.OnConstraintRemoved(type, linked));
            Try(
                from,
                () =>
                {
                    MyFixedGrids.BreakLink(grid, linked, from);
                    if (UnitFaults.Take(ref UnitFaults.FailUndock))
                        throw new InvalidOperationException("test fault");
                },
                () => GroupLinks.Mend(MyFixedGrids.Static)
            );
            Try(from, () => MyGridPhysicalHierarchy.Static.BreakLink(from.EntityId, grid, linked));
        }
        Try(from, grid.GridSystems.ConveyorSystem.FlagForRecomputation);
        Try(from, () => from.TimeOfConnection.ValidateAndSet(0));
    }

    /// <summary>One connector that throws must not stop the start of its unit: the base stood still for seconds or went
    /// offline over it.</summary>
    private static void Try(MyShipConnector block, Action step, Action mend = null)
    {
        try
        {
            step();
        }
        catch (Exception exception)
        {
            Log(
                "connector "
                    + block.EntityId
                    + " of grid "
                    + block.CubeGrid.EntityId
                    + " did not let go cleanly: "
                    + exception
            );
            if (mend != null)
                Try(block, mend);
        }
    }

    /// <summary>SE-3343, game thread, all grids of the unit are in the world: the connectors of the kept grids take the unit's
    /// state as new ones do, and connect in their next update. Otherwise they give up the connection to a grid that was built
    /// again.</summary>
    private static void DockAgain(IEnumerable<MyCubeGrid> kept, MyObjectBuilder_CubeGrid[] builders)
    {
        Dictionary<long, MyObjectBuilder_ShipConnector> docked = builders
            .SelectMany(grid => grid.CubeBlocks)
            .OfType<MyObjectBuilder_ShipConnector>()
            .Where(block => block.ConnectedEntityId != 0)
            .ToDictionary(block => block.EntityId);
        if (docked.Count == 0)
            return;
        foreach (
            MyShipConnector block in kept.SelectMany(grid => grid.GetFatBlocks<MyShipConnector>())
        )
        {
            if (
                block.m_other != null
                || !docked.TryGetValue(block.EntityId, out MyObjectBuilder_ShipConnector saved)
            )
                continue;
            DeltaAppliers.ApplyConnector(block, saved);
            block.m_isInitOnceBeforeFrameUpdate = true;
            block.NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
        }
    }

    /// <summary>Game thread: the pilots of the unit's state take their seats in the kept grid, as <c>MyCockpit.Init</c> does it:
    /// made now, seated in the seat's next update.</summary>
    private static void Seat(MyCubeGrid grid, MyObjectBuilder_CubeGrid builder)
    {
        foreach (
            MyObjectBuilder_Cockpit saved in builder.CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
        )
        {
            if (
                MyEntities.GetEntityById(saved.EntityId) is not MyCockpit cockpit
                || cockpit.CubeGrid != grid
            )
                continue;
            cockpit.m_pilotRelativeWorld = saved.PilotRelativeWorld?.GetMatrix();
            cockpit.m_pilotGunDefinition = saved.PilotGunDefinition;
            if (saved.Pilot == null || cockpit.Pilot != null)
                continue;
            var pilot = MyEntities.GetEntityById(saved.Pilot.EntityId) as MyCharacter;
            if (pilot == null)
                pilot =
                    MyEntities.CreateFromObjectBuilder(saved.Pilot, fadeIn: false) as MyCharacter;
            else if (pilot.UsingEntity is MyShipController other && other != cockpit)
                pilot = null;
            if (pilot == null)
            {
                Log(
                    "pilot "
                        + saved.Pilot.EntityId
                        + " of seat "
                        + saved.EntityId
                        + " could not be made"
                );
                continue;
            }
            KeptView.PilotsToCome(grid);
            cockpit.m_sitAnimation = saved.SitAnimation;
            cockpit.m_pilotJetpackEnabledBackup = saved.PilotJetpackEnabled;
            cockpit.m_savedPilot = pilot;
            cockpit.m_defferAttach = true;
            cockpit.m_singleWeaponMode = saved.UseSingleWeaponMode;
            cockpit.IsInFirstPersonView = saved.IsInFirstPersonView;
            cockpit.RegisterForUpdates();
            cockpit.NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
        }
    }
}
