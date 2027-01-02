using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Weapons;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;
using DoorStatus = Sandbox.ModAPI.Ingame.DoorStatus;
using IMyDoor = Sandbox.ModAPI.Ingame.IMyDoor;

namespace ClusterPlugin;

/// <summary>
/// Game-thread appliers that patch an entity to a newer builder (HandoverDelta.md §3; a ghost's shadow update in
/// GhostGrids.Shadow.cs). Each call reproduces the new builder's state for the paths the classifier assigned to its
/// tier; anything it cannot do throws, and the caller rebuilds the entity. The engine's own Deserialize paths are
/// what a fresh Init would run.
/// </summary>
internal static class DeltaAppliers
{
    internal static void Apply(
        MyEntity entity,
        MyObjectBuilder_EntityBase oldBuilder,
        MyObjectBuilder_EntityBase newBuilder,
        List<string> paths,
        HashSet<string> enabled
    )
    {
        Dictionary<MyEntity, uint> texts = BlockTexts.Before(entity, newBuilder);
        try
        {
            ApplyPaths(entity, oldBuilder, newBuilder, paths, enabled);
        }
        finally
        {
            // SE-3107: the clients that have the ghost.
            BlockTexts.SendChanged(texts);
        }
    }

    private static void ApplyPaths(
        MyEntity entity,
        MyObjectBuilder_EntityBase oldBuilder,
        MyObjectBuilder_EntityBase newBuilder,
        List<string> paths,
        HashSet<string> enabled
    )
    {
        bool pose = false;
        // The blocks with a component that differs, 0 for the entity itself.
        HashSet<long> components = new HashSet<long>();
        List<string> scalars = new List<string>();
        foreach (string residual in paths)
        {
            switch (DeltaClassifier.Classify(residual))
            {
                case DeltaClassifier.Tier.Pose:
                    pose = true;
                    break;
                case DeltaClassifier.Tier.Derived:
                    break;
                case DeltaClassifier.Tier.Component:
                    components.Add(BlockIdOf(residual));
                    break;
                case DeltaClassifier.Tier.Scalar:
                    scalars.Add(residual);
                    break;
                default:
                    throw new InvalidOperationException("path is not appliable: " + residual);
            }
        }
        if (pose)
            ApplyPose(entity, newBuilder);
        // SE-3358: one that fails costs the others nothing, so that the log has all that keep the grid from staying.
        List<string> failed = new List<string>();
        void Try(Action apply)
        {
            try
            {
                apply();
            }
            catch (InvalidOperationException exception)
            {
                failed.Add(exception.Message);
            }
        }
        foreach (long blockId in components)
            Try(() =>
            {
                if (blockId == 0)
                {
                    ApplyComponents(
                        (VRage.Game.Components.MyComponentContainer)entity.Components,
                        oldBuilder.ComponentContainer,
                        newBuilder.ComponentContainer,
                        "entity " + entity.EntityId
                    );
                    return;
                }
                MyCubeGrid grid =
                    entity as MyCubeGrid
                    ?? throw new InvalidOperationException("block component on a non-grid");
                MyObjectBuilder_CubeGrid gridBuilder = (MyObjectBuilder_CubeGrid)newBuilder;
                MyObjectBuilder_CubeBlock blockBuilder =
                    gridBuilder.CubeBlocks.FirstOrDefault(b => b.EntityId == blockId)
                    ?? throw new InvalidOperationException(
                        "block " + blockId + " missing from the new builder"
                    );
                MyCubeBlock block = FindBlock(grid, blockId);
                ApplyComponents(
                    (VRage.Game.Components.MyComponentContainer)block.Components,
                    ((MyObjectBuilder_CubeGrid)oldBuilder)
                        .CubeBlocks.FirstOrDefault(b => b.EntityId == blockId)
                        ?.ComponentContainer,
                    blockBuilder.ComponentContainer,
                    "block " + blockId
                );
            });
        HashSet<(long Block, string Field)> applied = new HashSet<(long, string)>();
        foreach (string residual in scalars)
        {
            int split = residual.IndexOf(": ", StringComparison.Ordinal);
            string path = split < 0 ? residual : residual.Substring(0, split);
            if (applied.Add((BlockIdOf(path), DeltaClassifier.Field(path))))
                Try(() => ApplyScalar(entity, newBuilder, path));
        }
        if (failed.Count > 0)
            throw new InvalidOperationException(string.Join(" + ", failed.Distinct()));
    }

    /// <summary>SE-3358: a component of this kind has a case in <see cref="ApplyComponent"/>.</summary>
    private static bool HasApplier(MyObjectBuilder_ComponentBase component) =>
        component
            is MyObjectBuilder_InventoryBase
                or MyObjectBuilder_UseObjectsComponent
                or MyObjectBuilder_ModStorageComponent
                or MyObjectBuilder_MultiTextPanelComponent
                or MyObjectBuilder_LcdSurfaceComponent
                or MyObjectBuilder_TimerComponent
                or MyObjectBuilder_MaintenancePanelComponent;

    /// <summary>SE-3358: the components of a container that differ from <paramref name="old"/> and have no applier. A new text
    /// on a block with a safe zone, for one, is no change of the zone. Any thread.</summary>
    private static List<MyObjectBuilder_ComponentContainer.ComponentData> ChangedWithoutApplier(
        MyObjectBuilder_ComponentContainer old,
        MyObjectBuilder_ComponentContainer next
    )
    {
        static MyObjectBuilder_CubeGrid Alone(
            MyObjectBuilder_ComponentContainer.ComponentData data
        ) =>
            new()
            {
                ComponentContainer = new MyObjectBuilder_ComponentContainer
                {
                    Components = data == null ? [] : [data],
                },
            };

        return (next?.Components ?? [])
            .Where(data =>
                data.Component != null
                && !HasApplier(data.Component)
                && ImportRoundTrip
                    .DiffPaths(
                        Alone(
                            old?.Components?.FirstOrDefault(was =>
                                was.TypeId == data.TypeId
                                && was.Component?.GetType() == data.Component.GetType()
                                && was.Component.SubtypeName == data.Component.SubtypeName
                            )
                        ),
                        Alone(data)
                    )
                    .Count > 0
            )
            .ToList();
    }

    /// <summary>SE-3358: the kinds of components that differ between two states of a grid with the same blocks and have no
    /// applier, any thread.</summary>
    internal static IEnumerable<string> WithoutApplier(
        MyObjectBuilder_CubeGrid old,
        MyObjectBuilder_CubeGrid next
    ) =>
        old
            .CubeBlocks.Zip(
                next.CubeBlocks,
                (was, now) => (was.ComponentContainer, now.ComponentContainer)
            )
            .Prepend((old.ComponentContainer, next.ComponentContainer))
            .SelectMany(pair => ChangedWithoutApplier(pair.Item1, pair.Item2))
            .Select(data => data.Component.TypeId.ToString())
            .Distinct();

    /// <summary>
    /// Re-applies component state to the EXISTING component instances only. The engine's own
    /// MyComponentContainer.Deserialize is an init path, not a re-apply: a missing or differently
    /// typed component is created and Add-ed (replacing what the block's Init wired up), and
    /// MyInventoryAggregate.Deserialize ADDS its child inventories again - a production block ended
    /// up with four inventories and InventoryIdx walked into GetInventoryBase(2) →
    /// InvalidBranchException on every import of partition 6458 (w22, 2026-08-21 20:42). So only
    /// components whose Deserialize is idempotent are re-applied in place (MyTimerComponent assigns
    /// fields; MyInventory.Init clears first); an aggregate is applied child by child in order;
    /// anything else throws and the entity is rebuilt.
    /// </summary>
    private static void ApplyComponents(
        VRage.Game.Components.MyComponentContainer container,
        MyObjectBuilder_ComponentContainer old,
        MyObjectBuilder_ComponentContainer builder,
        string what
    )
    {
        if (builder?.Components == null)
            return;
        List<MyObjectBuilder_ComponentContainer.ComponentData> without = ChangedWithoutApplier(
            old,
            builder
        );
        foreach (MyObjectBuilder_ComponentContainer.ComponentData data in builder.Components)
        {
            if (data.Component == null)
                continue;
            if (!HasApplier(data.Component) && !without.Contains(data))
                continue;
            Type instanceType = data.Component is MyObjectBuilder_ModCustomComponent custom
                ? VRage.Game.Components.MyComponentTypeFactory.Static.GetType(custom.ComponentType)
                : VRage.Game.Components.MyComponentFactory.Static.GetCreatedInstanceType(
                    data.Component.TypeId
                );
            if (instanceType == null)
                throw new InvalidOperationException(what + ": unknown component " + data.TypeId);
            Type keyType = VRage.Game.Components.MyComponentTypeFactory.Static.GetType(data.TypeId);
            Type registered = VRage.Game.Components.MyComponentTypeFactory.Static.GetComponentType(
                instanceType
            );
            if (registered != null)
                keyType = registered;
            bool found =
                typeof(VRage.Game.Components.Interfaces.IMySubtypedComponent).IsAssignableFrom(
                    keyType
                )
                    ? container.TryGet(
                        keyType,
                        VRage.Utils.MyStringHash.GetOrCompute(data.Component.SubtypeName),
                        out VRage.Game.Components.MyComponentBase component
                    )
                    : container.TryGet(keyType, out component);
            // SE-2916: a block's first custom data or mod storage adds the component; a new one takes the builder.
            if (
                !found
                && data.Component is MyObjectBuilder_ModStorageComponent
                && container
                    is VRage.Game.Components.MyEntityComponentContainer { Entity: MyEntity holder }
            )
            {
                Sandbox.Game.EntityComponents.MyModStorageComponent storage = new();
                holder.Storage = storage;
                storage.Deserialize(data.Component);
                continue;
            }
            if (!found)
                throw new InvalidOperationException(
                    what + ": component " + data.TypeId + " is not on the live entity"
                );
            if (component.GetType() != instanceType)
                throw new InvalidOperationException(
                    what
                        + ": component "
                        + data.TypeId
                        + " is a "
                        + component.GetType().Name
                        + " live, "
                        + instanceType.Name
                        + " in the builder"
                );
            ApplyComponent(component, data.Component, what);
        }
    }

    private static void ApplyComponent(
        VRage.Game.Components.MyComponentBase component,
        MyObjectBuilder_ComponentBase builder,
        string what
    )
    {
        switch (component)
        {
            case Sandbox.Game.Entities.Inventory.MyInventoryAggregate aggregate:
            {
                MyObjectBuilder_InventoryAggregate aggregateBuilder =
                    builder as MyObjectBuilder_InventoryAggregate
                    ?? throw new InvalidOperationException(
                        what + ": aggregate builder is " + builder.GetType().Name
                    );
                VRage.Collections.ListReader<VRage.Game.Components.MyComponentBase> children =
                    aggregate.ChildList.Reader;
                int count = aggregateBuilder.Inventories?.Count ?? 0;
                if (count != children.Count)
                    throw new InvalidOperationException(
                        what
                            + ": aggregate has "
                            + children.Count
                            + " inventories live, "
                            + count
                            + " in the builder"
                    );
                for (int i = 0; i < count; i++)
                    ApplyComponent(children[i], aggregateBuilder.Inventories[i], what);
                return;
            }
            case Sandbox.Game.MyInventory inventory:
                if (builder is not MyObjectBuilder_Inventory inventoryBuilder)
                    throw new InvalidOperationException(
                        what + ": inventory builder is " + builder.GetType().Name
                    );
                inventory.Init(inventoryBuilder);
                // The game tells the block of every item, and so of none: a gas generator would go on with the ice it had.
                if (inventory.ItemCount == 0 && !inventory.RemoveEntityOnEmpty)
                    inventory.OnContentsChanged();
                return;
            case Sandbox.Game.Components.MyUseObjectsComponent useObjects:
                // Deserialize only stores the builder; the detectors are built in OnAddedToScene,
                // which has not run for a dormant entity (and is ContainsKey-guarded anyway).
                if (builder is not MyObjectBuilder_UseObjectsComponent)
                    throw new InvalidOperationException(
                        what + ": use-objects builder is " + builder.GetType().Name
                    );
                useObjects.Deserialize(builder);
                return;
            case Sandbox.Game.EntityComponents.MyModStorageComponent modStorage:
                // SE-2851: a terminal block's custom data and the mods' storage; Deserialize replaces the dictionary.
                if (builder is not MyObjectBuilder_ModStorageComponent)
                    throw new InvalidOperationException(
                        what + ": mod storage builder is " + builder.GetType().Name
                    );
                modStorage.Deserialize(builder);
                return;
            case Sandbox.Game.EntityComponents.MyMultiTextPanelComponent panels:
                // SE-2851: the screens of a block (text, images, script); SetPanelData is the load path of each.
                if (builder is not MyObjectBuilder_MultiTextPanelComponent panelsBuilder)
                    throw new InvalidOperationException(
                        what + ": text panel builder is " + builder.GetType().Name
                    );
                int screens = panelsBuilder.TextPanelsContents?.Count ?? 0;
                if (screens != panels.SurfaceCount)
                    throw new InvalidOperationException(
                        what
                            + ": "
                            + panels.SurfaceCount
                            + " screens live, "
                            + screens
                            + " in the builder"
                    );
                for (int i = 0; i < screens; i++)
                {
                    TellScreen(panels.GetPanelComponent(i), panelsBuilder.TextPanelsContents[i]);
                    panels.GetPanelComponent(i)?.SelectedTexturesToDraw.Clear();
                    panels.SetPanelData(panelsBuilder.TextPanelsContents[i], i);
                }
                return;
            case SpaceEngineers.Game.EntityComponents.Blocks.MyLcdSurfaceComponent lcd:
                // SE-3168: the text panel block's own screen, as OnAddedToContainer fills it.
                if (builder is not MyObjectBuilder_LcdSurfaceComponent lcdBuilder)
                    throw new InvalidOperationException(
                        what + ": text panel builder is " + builder.GetType().Name
                    );
                if ((lcdBuilder.SelectedRotationIndex ?? 0) != lcd.SelectedRotationIndex)
                    throw new InvalidOperationException(what + ": another rotation of the screen");
                if (lcdBuilder.TextPanelContent != null && lcd.m_activePanelComponent != null)
                {
                    TellScreen(lcd.m_activePanelComponent, lcdBuilder.TextPanelContent);
                    lcd.m_activePanelComponent.SelectedTexturesToDraw.Clear();
                    lcd.PopulateActivePanel(lcdBuilder.TextPanelContent);
                    // The block has the text a second time: what scripts read and add to, and what the next edit is
                    // compared with.
                    if (lcd.Entity is MyTextPanel panel)
                    {
                        string text = lcd.m_activePanelComponent.Text;
                        panel.m_publicDescription.Clear().Append(text);
                        panel.m_publicDescriptionHelper.Clear().Append(text);
                        panel.m_descriptionPublicDirty = false;
                    }
                }
                return;
            case Sandbox.Game.Components.MyTimerComponent timer:
                if (builder is not MyObjectBuilder_TimerComponent)
                    throw new InvalidOperationException(
                        what + ": timer builder is " + builder.GetType().Name
                    );
                timer.Deserialize(builder);
                return;
            case SpaceEngineers.Game.EntityComponents.Blocks.MyMaintenancePanelComponent panel:
                if (builder is not MyObjectBuilder_MaintenancePanelComponent panelBuilder)
                    throw new InvalidOperationException(
                        what + ": maintenance panel builder is " + builder.GetType().Name
                    );
                // Its first update would take the state it was built with, and a shadow hasn't had that one yet.
                bool first = panel.m_builderToInitFrom != null;
                panel.m_builderToInitFrom = null;
                panel.SetOpen(panelBuilder.Open, instant: first);
                return;
            default:
                throw new InvalidOperationException(
                    what + ": no in-place applier for " + component.GetType().Name
                );
        }
    }

    private static readonly System.Text.RegularExpressions.Regex EntityIdRef =
        new System.Text.RegularExpressions.Regex(
            @"#-?\d+",
            System.Text.RegularExpressions.RegexOptions.Compiled
        );

    internal static string Shorten(string residual, int max)
    {
        string text = EntityIdRef.Replace(
            residual.Replace("MyObjectBuilder_Sector/SectorObjects/", ""),
            ""
        );
        return text.Length <= max ? text : text.Substring(0, max) + "…";
    }

    private static readonly System.Text.RegularExpressions.Regex BlockRef =
        new System.Text.RegularExpressions.Regex(
            @"/CubeBlocks/MyObjectBuilder_CubeBlock#(-?\d+)/",
            System.Text.RegularExpressions.RegexOptions.Compiled
        );
    private static readonly System.Text.RegularExpressions.Regex PilotRef =
        new System.Text.RegularExpressions.Regex(
            @"/Pilot/",
            System.Text.RegularExpressions.RegexOptions.Compiled
        );

    private static long BlockIdOf(string residual)
    {
        System.Text.RegularExpressions.Match m = BlockRef.Match(residual);
        return m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    }

    private static MyCubeBlock FindBlock(MyCubeGrid grid, long blockId)
    {
        foreach (MyCubeBlock block in grid.GetFatBlocks())
            if (block.EntityId == blockId)
                return block;
        throw new InvalidOperationException(
            "block " + blockId + " not on grid " + grid.EntityId + " (armour blocks have no entity)"
        );
    }

    private static void ApplyPose(MyEntity entity, MyObjectBuilder_EntityBase builder)
    {
        if (builder.PositionAndOrientation.HasValue)
        {
            MatrixD matrix = builder.PositionAndOrientation.Value.GetMatrix();
            entity.PositionComp.SetWorldMatrix(ref matrix, null, forceUpdate: true);
        }
        if (entity.Physics == null)
            return;
        switch (builder)
        {
            case MyObjectBuilder_CubeGrid grid:
                entity.Physics.LinearVelocity = grid.LinearVelocity;
                entity.Physics.AngularVelocity = grid.AngularVelocity;
                break;
            case MyObjectBuilder_Character character:
                entity.Physics.LinearVelocity = character.LinearVelocity;
                break;
            case MyObjectBuilder_FloatingObject:
                break;
        }
    }

    private static void ApplyScalar(
        MyEntity entity,
        MyObjectBuilder_EntityBase newBuilder,
        string path
    )
    {
        string leaf = DeltaClassifier.Field(path);
        long blockId = BlockIdOf(path);
        if (PilotRef.IsMatch(path))
            throw new InvalidOperationException("pilot scalar not appliable yet: " + leaf);
        if (blockId != 0)
        {
            MyCubeGrid grid =
                entity as MyCubeGrid
                ?? throw new InvalidOperationException("block scalar on a non-grid");
            MyObjectBuilder_CubeBlock blockBuilder =
                ((MyObjectBuilder_CubeGrid)newBuilder).CubeBlocks.FirstOrDefault(b =>
                    b.EntityId == blockId
                )
                ?? throw new InvalidOperationException(
                    "block " + blockId + " missing from the new builder"
                );
            MyCubeBlock block = FindBlock(grid, blockId);
            ApplyBlockScalar(block, blockBuilder, leaf);
            return;
        }
        switch (entity, newBuilder, leaf)
        {
            case (MyCharacter character, MyObjectBuilder_Character cb, "MovementState"):
                character.SetCurrentMovementState(cb.MovementState);
                return;
            case (MyCharacter character, MyObjectBuilder_Character cb, "EnvironmentOxygenLevel"):
                character.EnvironmentOxygenLevelSync.SetLocalValue(cb.EnvironmentOxygenLevel);
                return;
            // SE-3168: without the wake-up of the grid's own setter, a shadow's body stays off.
            case (MyCubeGrid grid, MyObjectBuilder_CubeGrid saved, "DampenersEnabled"):
                if (grid.EntityThrustComponent != null)
                    grid.EntityThrustComponent.DampenersEnabled = saved.DampenersEnabled;
                grid.m_dampenersEnabled.Value = saved.DampenersEnabled;
                return;
            case (_, _, "DisplayName"):
                entity.DisplayName = newBuilder is MyObjectBuilder_CubeGrid named
                    ? named.DisplayName
                    : newBuilder.Name;
                return;
            case (_, _, "Name"):
                entity.Name = newBuilder.Name;
                return;
        }
        throw new InvalidOperationException(
            "entity scalar not appliable: " + leaf + " on " + entity.GetType().Name
        );
    }

    private static readonly HarmonyLib.AccessTools.FieldRef<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    > PbStorage = HarmonyLib.AccessTools.FieldRefAccess<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    >("m_storageData");
    private static readonly HarmonyLib.AccessTools.FieldRef<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    > PbProgram = HarmonyLib.AccessTools.FieldRefAccess<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    >("m_programData");
    private static readonly HarmonyLib.AccessTools.FieldRef<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    > PbEditor = HarmonyLib.AccessTools.FieldRefAccess<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    >("m_editorData");
    private static readonly HarmonyLib.AccessTools.FieldRef<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    > PbArgument = HarmonyLib.AccessTools.FieldRefAccess<
        Sandbox.Game.Entities.Blocks.MyProgrammableBlock,
        string
    >("m_terminalRunArgument");

    /// <summary>SE-3050, game thread: a timer block of a grid that is simulated from now on goes on as
    /// <paramref name="saved"/> has it: the time left, and a trigger that is due in the next frame, which a timer that
    /// triggers itself always has. A difference in that trigger alone is no change to the shadow stream.</summary>
    internal static void ResumeTimer(MyTimerBlock timer, MyObjectBuilder_TimerBlock saved)
    {
        timer.m_countdownMsCurrent = saved.CurrentTime;
        timer.IsCountingDown = saved.IsCountingDown;
        MyEntityUpdateEnum updates =
            timer.NeedsUpdate
            & ~(MyEntityUpdateEnum.EACH_10TH_FRAME | MyEntityUpdateEnum.BEFORE_NEXT_FRAME);
        if (saved.IsCountingDown)
            updates |= MyEntityUpdateEnum.EACH_10TH_FRAME;
        if (saved.JustTriggered)
            updates |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
        timer.NeedsUpdate = updates;
    }

    private static void ApplyGun(Sandbox.Game.Weapons.MyGunBase gun, MyObjectBuilder_GunBase saved)
    {
        if (
            gun == null
            || saved == null
            || gun.CurrentAmmoMagazineId.SubtypeName != saved.CurrentAmmoMagazineName
        )
            throw new InvalidOperationException("another ammo magazine");
        gun.SelectedAmmoType = saved.SelectedAmmoType;
        gun.SetCurrentAmmo(saved.RemainingAmmo, triggerStackSplit: false);
        gun.CurrentMagazines = saved.RemainingMagazines;
        gun.LastShootTime = new DateTime(saved.LastShootTime);
    }

    internal static void ApplyConnector(
        MyShipConnector connector,
        MyObjectBuilder_ShipConnector saved
    )
    {
        connector.TimeOfConnection.SetLocalValue(saved.TimeOfConnection);
        MyDeltaTransform? masterToSlave =
            saved.Connected ? default(MyDeltaTransform)
            : saved.MasterToSlaveTransform is { } transform ? (MyDeltaTransform)transform
            : null;
        bool master = saved.IsMaster ?? saved.ConnectedEntityId < connector.EntityId;
        connector.IsMaster = master;
        connector.m_connectionState.SetLocalValue(
            new MyShipConnector.State
            {
                IsMaster = master,
                OtherEntityId = saved.ConnectedEntityId,
                MasterToSlave = masterToSlave,
                MasterToSlaveGrid = saved.MasterToSlaveGrid,
            }
        );
        connector.m_approaching.SetLocalValue(saved.IsApproaching);
        connector.m_connecting.SetLocalValue(saved.IsConnecting);
    }

    /// <summary>SE-3168: a sound block as Init takes it from the builder. The clients of this node hear the start and the
    /// stop.</summary>
    private static void ApplySound(MySoundBlock sound, MyObjectBuilder_SoundBlock saved)
    {
        sound.Volume = saved.Volume;
        sound.Range = saved.Range;
        sound.LoopPeriod = saved.LoopPeriod;
        sound.m_cueIdString.Value = saved.CueName ?? "";
        // A jukebox has its own events.
        if (saved.IsPlaying != sound.m_isPlaying && sound is not MyJukebox)
            if (saved.IsPlaying)
                MyMultiplayer.RaiseEvent(sound, x => x.PlaySound);
            else
                MyMultiplayer.RaiseEvent(sound, x => x.StopSound);
        sound.m_isPlaying = saved.IsPlaying;
        sound.m_isLooping = saved.IsLoopableSound;
        if (!saved.IsPlaying)
            return;
        sound.m_playingSoundName = saved.CueName;
        sound.m_soundStartTime =
            Stopwatch.GetTimestamp() - (long)(saved.ElapsedSoundSeconds * Stopwatch.Frequency);
    }

    // A screen's text and images reach the clients that have the block by the game's own events only.
    private static void TellScreen(
        MyTextPanelComponent screen,
        VRage.Game.ObjectBuilders.MySerializedTextPanelData saved
    )
    {
        if (screen == null)
            return;
        string text = saved.Text ?? "";
        if (screen.Text != text)
            screen.m_changeTextRequest?.Invoke(screen, text);
        List<string> before = screen
            .SelectedTexturesToDraw.Select(image => image.Id.SubtypeName)
            .ToList();
        List<string> now = saved.SelectedImages ?? new List<string>();
        if (before.SequenceEqual(now))
            return;
        int[] Places(List<string> images) =>
            images
                .Select(image => screen.Definitions.FindIndex(each => each.Id.SubtypeName == image))
                .Where(index => index >= 0)
                .ToArray();
        screen.RemoveImagesFromSelectionRequest?.Invoke(screen, Places(before));
        screen.AddImagesToSelectionRequest?.Invoke(screen, Places(now));
    }

    /// <summary>More entries than this of an assembler's old queue stay on a client that keeps its copy.</summary>
    private const int MaxQueue = 20;

    /// <summary>Game thread: a client keeps its copy of the block, and of these values the game tells the changes only: a
    /// tank's level and an assembler's queue.</summary>
    internal static void TellUnsynced(ulong client, MyCubeBlock block)
    {
        if (block is MyGasTank tank)
            GridBlocks.Only(
                client,
                () => MyMultiplayer.RaiseEvent(tank, x => x.OnFilledRatioCallback, tank.FilledRatio)
            );
        else if (block is MyAssembler assembler)
        {
            // An event only takes the type that declares it.
            MyProductionBlock production = assembler;
            List<MyProductionBlock.QueueItem> now = assembler.m_queue.ToList();
            MyProductionBlock.QueueItem? current = assembler.m_currentQueueItem;
            // The removal runs here as well: with the queue empty it does nothing.
            assembler.m_queue.Clear();
            GridBlocks.Only(
                client,
                () =>
                {
                    for (int i = 0; i < MaxQueue; i++)
                        MyMultiplayer.RaiseEvent(
                            production,
                            x => x.OnRemoveQueueItem,
                            0,
                            MyFixedPoint.MaxValue,
                            assembler.CurrentProgress
                        );
                    AddToQueue(production, now);
                }
            );
            assembler.m_queue.AddRange(now);
            assembler.m_currentQueueItem = current;
        }
    }

    private static void AddToQueue(
        MyProductionBlock production,
        List<MyProductionBlock.QueueItem> items
    )
    {
        for (int index = 0; index < items.Count; index++)
            MyMultiplayer.RaiseEvent(
                production,
                x => x.OnAddQueueItemSuccess,
                index,
                (SerializableDefinitionId)items[index].Blueprint.Id,
                items[index].Amount
            );
    }

    // The game's own steps, so that the clients that have the block get them too.
    private static void ApplyQueue(
        MyProductionBlock production,
        MyObjectBuilder_ProductionBlock saved
    )
    {
        List<MyProductionBlock.QueueItem> now = new List<MyProductionBlock.QueueItem>();
        production.m_nextItemId = saved.NextItemId;
        foreach (
            MyObjectBuilder_ProductionBlock.QueueItem item in saved.Queue
                ?? Array.Empty<MyObjectBuilder_ProductionBlock.QueueItem>()
        )
        {
            MyProductionBlock.QueueItem queued = production.DeserializeQueueItem(item);
            if (queued.Blueprint != null)
                now.Add(queued);
        }
        List<MyProductionBlock.QueueItem> before = production.m_queue.ToList();
        production.m_queue.Clear();
        // The one an earlier simulation here was at.
        production.m_currentQueueItem = null;
        if (
            !before
                .Select(item => (item.Blueprint, item.Amount))
                .SequenceEqual(now.Select(item => (item.Blueprint, item.Amount)))
        )
        {
            // Raised with the queue empty: this one runs here as well, and only the clients are to do something.
            float progress = (production as MyAssembler)?.CurrentProgress ?? 0;
            for (int index = before.Count - 1; index >= 0; index--)
                MyMultiplayer.RaiseEvent(
                    production,
                    x => x.OnRemoveQueueItem,
                    index,
                    before[index].Amount,
                    progress
                );
            AddToQueue(production, now);
        }
        production.m_queue.AddRange(now);
    }

    /// <summary>SE-3358: the radius as Init takes it, a tenth of the largest one when none is saved.</summary>
    private static float Radius(float saved, float largest) =>
        MathHelper.Clamp(saved > 0f ? saved : largest / 10f, 1f, largest);

    private static readonly HarmonyLib.AccessTools.FieldRef<
        VRage.Sync.SyncBase,
        Action<VRage.Sync.SyncBase>
    > OnSyncChanged = HarmonyLib.AccessTools.FieldRefAccess<
        VRage.Sync.SyncBase,
        Action<VRage.Sync.SyncBase>
    >("ValueChanged");

    /// <summary>SE-3358: the clients get the value, and the sensor's toolbar isn't used: the node that simulates the grid has
    /// done that.</summary>
    private static void ApplySensor(MySensorBlock sensor, bool active)
    {
        ref Action<VRage.Sync.SyncBase> handlers = ref OnSyncChanged(sensor.m_active);
        Action<VRage.Sync.SyncBase> own = handlers;
        handlers = null;
        try
        {
            sensor.m_active.SetLocalValue(active);
        }
        finally
        {
            handlers = own;
        }
    }

    /// <summary>SE-3414: a door goes on as in a grid that is built: from where it is in the new state, in the direction of its
    /// switch. Also when only its place changed: someone can open and close it between two states, and a door that had
    /// stopped here would stay half open after the start. The clients move a door to the end its status names, so they get the
    /// status as well: an older one would turn their door around.</summary>
    private static void ApplyDoor(MyDoorBase door, MyObjectBuilder_DoorBase saved)
    {
        switch (door, saved)
        {
            case (MyAirtightDoorGeneric airtight, MyObjectBuilder_AirtightDoorGeneric builder):
                float opening = MathHelper.Clamp(builder.CurrOpening, 0f, 1f);
                airtight.m_currOpening = opening;
                if (airtight.m_open.Value == builder.Open)
                    airtight.OnOpenChanged(null);
                else
                    airtight.m_open.Value = builder.Open;
                // That moved a door with power on by a millisecond.
                airtight.m_currOpening = opening;
                DoorStatus status = ((IMyDoor)airtight).Status;
                airtight.m_syncTargetStatus.Value = status;
                // As after Init: what waits for an opened door isn't told a second time.
                airtight.m_initUpdate = status is DoorStatus.Open or DoorStatus.Closed;
                return;
            case (MyDoor sliding, MyObjectBuilder_Door { Opening: >= 0 } builder):
                sliding.m_currOpening = MathHelper.Clamp(builder.Opening, 0f, sliding.MaxOpen);
                sliding.m_open.Value = builder.State;
                // The game does this only once the door has its moving parts, which a ghost may lack until it starts.
                sliding.m_currSpeed = builder.State
                    ? sliding.m_openingSpeed
                    : -sliding.m_openingSpeed;
                sliding.m_lastUpdateTime = MySandboxGame.TotalGamePlayTimeInMilliseconds;
                sliding.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
                sliding.m_syncTargetStatus.Value = ((IMyDoor)sliding).Status;
                return;
            case (MyAdvancedDoor gate, MyObjectBuilder_AdvancedDoor builder):
                gate.m_open.Value = builder.Open;
                return;
            default:
                throw new InvalidOperationException(
                    "no in-place applier for " + door.GetType().Name
                );
        }
    }

    private static void ApplyBlockScalar(
        MyCubeBlock block,
        MyObjectBuilder_CubeBlock builder,
        string leaf
    )
    {
        switch (block, builder, leaf)
        {
            case (MyGasTank tank, MyObjectBuilder_GasTank gb, "FilledRatio"):
                ((Sandbox.ModAPI.IMyGasTank)tank).ChangeFilledRatio(gb.FilledRatio, false);
                // The game tells the clients of a change by gas only.
                MyMultiplayer.RaiseEvent(
                    tank,
                    x => x.OnFilledRatioCallback,
                    (double)gb.FilledRatio
                );
                return;
            case (MyBatteryBlock battery, MyObjectBuilder_BatteryBlock bb, "CurrentStoredPower"):
                battery.CurrentStoredPower = bb.CurrentStoredPower;
                // The game sends it with a change by power only.
                battery.m_storedPower.Value = battery.CurrentStoredPower;
                // From an earlier simulation here: a battery set to recharge would never charge again.
                battery.m_isFull.Value = false;
                return;
            case (
                MyFueledPowerProducer producer,
                MyObjectBuilder_FueledPowerProducer fp,
                "Capacity"
            ):
                producer.Capacity = MathHelper.Clamp(fp.Capacity, 0f, producer.GetMaxCapacity());
                // Its tank was full or got nothing in an earlier simulation here: it would ask for no fuel.
                (producer as MyGasFueledPowerProducer)?.MarkForUpdate();
                return;
            case (MyTerminalBlock terminal, MyObjectBuilder_TerminalBlock tb, "CustomName"):
                terminal.SetCustomName(tb.CustomName ?? string.Empty);
                return;
            // The clients of this node have the block already.
            case ({ IDModule: not null }, _, "Owner" or "ShareMode"):
                block.ChangeOwner(builder.Owner, builder.ShareMode);
                MyMultiplayer.RaiseEvent(
                    block.CubeGrid,
                    x => x.OnChangeOwner,
                    block.EntityId,
                    builder.Owner,
                    builder.ShareMode
                );
                return;
            case (MyTerminalBlock terminal, MyObjectBuilder_TerminalBlock tb, "ShowOnHUD"):
                terminal.ShowOnHUD = tb.ShowOnHUD;
                return;
            case (MyTerminalBlock terminal, MyObjectBuilder_TerminalBlock tb, "ShowInTerminal"):
                terminal.ShowInTerminal = tb.ShowInTerminal;
                return;
            case (
                MyTerminalBlock terminal,
                MyObjectBuilder_TerminalBlock tb,
                "ShowInToolbarConfig"
            ):
                terminal.ShowInToolbarConfig = tb.ShowInToolbarConfig;
                return;
            case (MyTerminalBlock terminal, MyObjectBuilder_TerminalBlock tb, "ShowInInventory"):
                terminal.ShowInInventory = tb.ShowInInventory;
                return;
            // SE-3369: set once, when an NPC's block becomes a player's.
            case (
                MyTerminalBlock terminal,
                MyObjectBuilder_TerminalBlock tb,
                "IsSurvivalModeForced"
            ):
                terminal.m_isSurvivalModeForced.Value = tb.IsSurvivalModeForced;
                return;
            case (MyFunctionalBlock functional, MyObjectBuilder_FunctionalBlock fb, "Enabled"):
                functional.Enabled = fb.Enabled;
                return;
            // SE-2851: the script fields as Init sets them. The block holds no script instance yet (it is made in its
            // first update, which a dormant import or a shadow does not get), so GetObjectBuilder reads them back.
            case (
                Sandbox.Game.Entities.Blocks.MyProgrammableBlock pb,
                MyObjectBuilder_MyProgrammableBlock pbb,
                "Storage"
            ):
                PbStorage(pb) = pbb.Storage;
                return;
            case (
                Sandbox.Game.Entities.Blocks.MyProgrammableBlock pb,
                MyObjectBuilder_MyProgrammableBlock pbb,
                "Program"
            ):
                PbProgram(pb) = pbb.Program;
                PbEditor(pb) = pbb.Program;
                return;
            case (
                Sandbox.Game.Entities.Blocks.MyProgrammableBlock pb,
                MyObjectBuilder_MyProgrammableBlock pbb,
                "DefaultRunArgument"
            ):
                PbArgument(pb) = pbb.DefaultRunArgument;
                return;
            // SE-3050: only the values. A shadow gets no updates; ResumeTimer sets those when the grid is simulated.
            case (MyTimerBlock timer, MyObjectBuilder_TimerBlock saved, "CurrentTime"):
                timer.m_countdownMsCurrent = saved.CurrentTime;
                return;
            case (MyTimerBlock timer, MyObjectBuilder_TimerBlock saved, "IsCountingDown"):
                timer.IsCountingDown = saved.IsCountingDown;
                return;
            // SE-3168: a seat in use.
            case (MyCockpit seat, MyObjectBuilder_Cockpit saved, "OxygenLevel"):
                seat.m_oxygenFillLevel.SetLocalValue(saved.OxygenLevel);
                return;
            case (MyCockpit seat, MyObjectBuilder_Cockpit saved, "TargetData"):
                seat.TargetData.TargetId = saved.TargetData.TargetId;
                seat.TargetData.IsTargetLocked = saved.TargetData.IsTargetLocked;
                seat.TargetData.LockingProgress = saved.TargetData.LockingProgress;
                return;
            case (MyShipController seat, MyObjectBuilder_ShipController saved, "OccupiedAt"):
                seat.m_occupiedAt.SetLocalValue(saved.OccupiedAt);
                return;
            // SE-3168: a turret that turns, a hinge or a piston that moves, a door, a drive that charges.
            case (MyLargeTurretBase turret, MyObjectBuilder_TurretBase saved, "Rotation"):
                turret.Rotation = saved.Rotation;
                turret.SyncRotationAndOrientation();
                return;
            case (MyLargeTurretBase turret, MyObjectBuilder_TurretBase saved, "Elevation"):
                turret.Elevation = saved.Elevation;
                turret.SyncRotationAndOrientation();
                return;
            // SE-3358: a searchlight that follows a target or turns while idle.
            case (MySearchlight light, MyObjectBuilder_Searchlight saved, "Rotation"):
                light.Rotation = saved.Rotation;
                light.SyncRotationAndOrientation();
                return;
            case (MySearchlight light, MyObjectBuilder_Searchlight saved, "Elevation"):
                light.Elevation = saved.Elevation;
                light.SyncRotationAndOrientation();
                return;
            // The value the terminal sets too: with an older one there, setting that again would do nothing.
            case (MyRadioAntenna antenna, MyObjectBuilder_RadioAntenna saved, "BroadcastRadius"):
                antenna.m_radius.Value = Radius(
                    saved.BroadcastRadius,
                    (
                        (Sandbox.Definitions.MyRadioAntennaDefinition)antenna.BlockDefinition
                    ).MaxBroadcastRadius
                );
                if (antenna.RadioBroadcaster.BroadcastRadius != antenna.m_radius.Value)
                    antenna.ChangeRadius();
                return;
            case (MyBeacon beacon, MyObjectBuilder_Beacon saved, "BroadcastRadius"):
                beacon.m_radius.Value = Radius(
                    saved.BroadcastRadius,
                    beacon.Definition.MaxBroadcastRadius
                );
                if (beacon.RadioBroadcaster.BroadcastRadius != beacon.m_radius.Value)
                    beacon.ChangeRadius();
                return;
            case (MyGasTank tank, MyObjectBuilder_GasTank saved, "IsStockpiling"):
                tank.SetStockpilingState(saved.IsStockpiling);
                MyMultiplayer.RaiseEvent(tank, x => x.OnStockpileModeCallback, saved.IsStockpiling);
                return;
            case (MySensorBlock sensor, MyObjectBuilder_SensorBlock saved, "IsActive"):
                ApplySensor(sensor, saved.IsActive);
                return;
            // Who looks through a camera is the client's own; a camera that is built drops it.
            case (MyCameraBlock, _, "IsActive"):
                return;
            case (MyLargeTurretBase turret, MyObjectBuilder_TurretBase saved, "GunBase"):
                ApplyGun(turret.m_gunBase, saved.GunBase);
                return;
            case (MyUserControllableGun gun, MyObjectBuilder_UserControllableGun, "GunBase"):
                ApplyGun(
                    gun.GunBase,
                    HarmonyLib.AccessTools.Field(builder.GetType(), "GunBase")?.GetValue(builder)
                        as MyObjectBuilder_GunBase
                );
                return;
            case (MyMotorStator rotor, MyObjectBuilder_MotorStator saved, "CurrentAngle"):
                rotor.CurrentAngle = saved.CurrentAngle;
                return;
            case (MyPistonBase piston, MyObjectBuilder_PistonBase saved, "CurrentPosition"):
                piston.m_currentPos = MathHelper.Clamp(
                    saved.CurrentPosition,
                    piston.BlockDefinition.Minimum,
                    piston.BlockDefinition.Maximum
                );
                return;
            case (
                MyDoorBase door,
                MyObjectBuilder_DoorBase saved,
                "Open"
                    or "State"
                    or "CurrOpening"
                    or "Opening"
            ):
                ApplyDoor(door, saved);
                return;
            case (MyJumpDrive drive, MyObjectBuilder_JumpDrive saved, "StoredPower"):
                drive.m_storedPower.Value = Math.Min(
                    saved.StoredPower,
                    drive.BlockDefinition.PowerNeededForJump
                );
                return;
            case (
                MyProductionBlock production,
                MyObjectBuilder_ProductionBlock saved,
                "Queue"
                    or "NextItemId"
            ):
                ApplyQueue(production, saved);
                return;
            case (MyAssembler assembler, MyObjectBuilder_Assembler saved, "OtherQueue"):
                assembler.m_otherQueue.Clear();
                foreach (
                    MyObjectBuilder_ProductionBlock.QueueItem item in saved.OtherQueue
                        ?? Array.Empty<MyObjectBuilder_ProductionBlock.QueueItem>()
                )
                    if (
                        Sandbox.Definitions.MyDefinitionManager.Static.TryGetBlueprintDefinitionByResultId(
                            item.Id
                        ) is
                        { } blueprint
                    )
                        assembler.m_otherQueue.Add(
                            new MyProductionBlock.QueueItem
                            {
                                Blueprint = blueprint,
                                Amount = item.Amount,
                            }
                        );
                return;
            case (MyAssembler assembler, MyObjectBuilder_Assembler saved, "CurrentProgress"):
                assembler.CurrentProgress = saved.CurrentProgress;
                return;
            // SE-3168: a connector's lock, as Init takes it from the builder. The shadow has no constraint.
            case (
                MyShipConnector connector,
                MyObjectBuilder_ShipConnector saved,
                "ConnectedEntityId"
                    or "IsMaster"
                    or "TimeOfConnection"
                    or "IsApproaching"
                    or "IsConnecting"
                    or "MasterToSlaveGrid"
            ):
                ApplyConnector(connector, saved);
                return;
            // SE-3168: what scripts and pilots switch in flight, as Init takes it from the builder.
            case (MyBatteryBlock battery, MyObjectBuilder_BatteryBlock saved, "ChargeMode"):
                battery.ChargeMode = (Sandbox.ModAPI.Ingame.ChargeMode)saved.ChargeMode;
                return;
            case (MyBatteryBlock battery, MyObjectBuilder_BatteryBlock saved, "ProducerEnabled"):
                battery.SourceComp.SetProductionEnabledByType(
                    Sandbox.Game.EntityComponents.MyResourceDistributorComponent.ElectricityId,
                    saved.ProducerEnabled
                );
                return;
            case (MyThrust thrust, MyObjectBuilder_Thrust saved, "ThrustOverride"):
                float force = thrust.BlockDefinition.ForceMagnitude;
                thrust.m_thrustOverride.Value =
                    MathHelper.Clamp(saved.ThrustOverride, 0f, force) * 100f / force;
                return;
            case (MyGyro gyro, MyObjectBuilder_Gyro saved, "GyroPower"):
                gyro.GyroPower = MathHelper.Clamp(saved.GyroPower, 0f, 1f);
                return;
            case (MyGyro gyro, MyObjectBuilder_Gyro saved, "GyroOverride"):
                gyro.GyroOverride = saved.GyroOverride;
                return;
            case (MyGyro gyro, MyObjectBuilder_Gyro saved, "TargetAngularVelocity"):
                gyro.SetGyroTorque(saved.TargetAngularVelocity);
                return;
            case (MyMotorStator rotor, MyObjectBuilder_MotorStator saved, "TargetVelocity"):
                rotor.TargetVelocity.Value =
                    MathHelper.Clamp(saved.TargetVelocity, -1f, 1f) * rotor.MaxRotorAngularVelocity;
                return;
            case (
                MyLightingBlock light,
                MyObjectBuilder_LightingBlock saved,
                "ColorRed"
                    or "ColorGreen"
                    or "ColorBlue"
                    or "ColorAlpha"
            ):
                light.LightColorSync.Value = new Color(
                    saved.ColorRed,
                    saved.ColorGreen,
                    saved.ColorBlue,
                    saved.ColorAlpha
                );
                return;
            case (
                MyJukebox box,
                MyObjectBuilder_Jukebox saved,
                "IsJukeboxPlaying"
                    or "CurrentSound"
                    or "SelectedSounds"
            ):
                box.m_selectedSounds = saved.SelectedSounds?.ToList() ?? new List<string>();
                box.m_currentSound.Value = saved.CurrentSound;
                if (saved.IsJukeboxPlaying && !box.IsJukeboxPlaying)
                    MyMultiplayer.RaiseEvent(box, x => x.PlayJukeboxSound, false);
                else if (!saved.IsJukeboxPlaying && box.IsJukeboxPlaying)
                    MyMultiplayer.RaiseEvent(box, x => x.StopJukeboxSound);
                box.m_isJukeboxPlaying.SetLocalValue(saved.IsJukeboxPlaying);
                return;
            case (
                MySoundBlock sound,
                MyObjectBuilder_SoundBlock saved,
                "CueName"
                    or "IsPlaying"
                    or "IsLoopableSound"
                    or "Volume"
                    or "Range"
                    or "LoopPeriod"
            ):
                ApplySound(sound, saved);
                return;
        }
        throw new InvalidOperationException(
            "block scalar not appliable: " + leaf + " on " + block.GetType().Name
        );
    }
}
