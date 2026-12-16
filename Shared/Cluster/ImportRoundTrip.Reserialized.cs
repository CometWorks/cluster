using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using VRage;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

/// <summary>
/// SE-2180: state the gate's own re-serialization rewrites on the target, so it is not what the import
/// carried. Both helpers edit only the target builders built for the comparison, never live entities.
/// </summary>
internal static partial class ImportRoundTrip
{
    /// <summary>
    /// Puts back the mod storage values the entity held when the import activated it.
    /// </summary>
    /// <remarks>
    /// Mods keep their runtime state in <c>MyModStorageComponent</c> and reset it when a block loads: WeaponCore's
    /// <c>ResetToFreshLoadState</c> clears weapon ids, heat, reload ids and revisions, a Defense Shields emitter's
    /// <c>StorageSetup</c> clears Suspend, Mode and BoundingRange. They write it back from
    /// <c>MyGameLogicComponent.IsSerialized</c>, which the gate's own <c>GetObjectBuilder</c> calls (WeaponCore,
    /// the DS emitter, ToolCore), or from their update loop, which runs on the importing node even while the
    /// entity is frozen (DS controllers: <c>SaveAndSendAll</c> bumps the client-sync counter <c>MId</c>). A save
    /// and reload on one server does the same. What the import carried is the storage as activated, right after
    /// the Add and before any frame, so that is what is compared.
    ///
    /// What the gate no longer sees: a change a mod makes to its own storage between activation and the
    /// comparison. That is the mod's response to being loaded, not data the transfer carried, and the source's
    /// storage is compared against the activated copy, so a value the import lost or changed still differs and
    /// stays a residual.
    /// </remarks>
    /// <param name="loaded">Storage per entity id (the entity itself and its blocks) at activation.</param>
    /// <returns>"entityId/key" of every value put back.</returns>
    internal static List<string> KeepLoadedModStorage(
        MyObjectBuilder_EntityBase builder,
        IReadOnlyDictionary<long, Dictionary<Guid, string>> loaded
    )
    {
        List<string> kept = new List<string>();
        Keep(builder.EntityId, builder.ComponentContainer);
        if (builder is MyObjectBuilder_CubeGrid grid)
            foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
                Keep(block.EntityId, block.ComponentContainer);
        return kept;

        void Keep(long id, MyObjectBuilder_ComponentContainer container)
        {
            if (container?.Components == null || !loaded.TryGetValue(id, out var before))
                return;
            foreach (var data in container.Components)
            {
                if (
                    data.Component
                    is not MyObjectBuilder_ModStorageComponent { Storage: { } storage }
                )
                    continue;
                foreach (Guid key in storage.Dictionary.Keys.ToList())
                    if (before.TryGetValue(key, out string value) && storage[key] != value)
                    {
                        storage[key] = value;
                        kept.Add(id + "/" + key);
                    }
            }
        }
    }

    /// <summary>
    /// Compares the source's vending machine items where the target's Init threw them away.
    /// </summary>
    /// <remarks>
    /// <c>MyVendingMachine.Init</c> clears PlayerItems and refills them from the block definition's
    /// DefaultItems whenever that list is not empty, so whatever the import carried, the target holds the
    /// definition's items, as it would after a save and reload on one server. DNSK's dispenser lists a
    /// consumable its mod never defines (SE-2180). The live block is left alone.
    /// </remarks>
    /// <param name="rebuildsItems">True for a block whose definition has DefaultItems.</param>
    /// <returns>Entity ids of the blocks whose items were taken from the source.</returns>
    internal static List<long> KeepSourcePlayerItems(
        MyObjectBuilder_EntityBase source,
        MyObjectBuilder_EntityBase imported,
        Func<MyObjectBuilder_VendingMachine, bool> rebuildsItems
    )
    {
        List<long> kept = new List<long>();
        if (
            source is not MyObjectBuilder_CubeGrid sourceGrid
            || imported is not MyObjectBuilder_CubeGrid importedGrid
        )
            return kept;
        Dictionary<long, MyObjectBuilder_VendingMachine> sourceMachines = sourceGrid
            .CubeBlocks.OfType<MyObjectBuilder_VendingMachine>()
            .Where(block => block.EntityId != 0)
            .GroupBy(block => block.EntityId)
            .ToDictionary(group => group.Key, group => group.First());
        foreach (
            MyObjectBuilder_VendingMachine block in importedGrid.CubeBlocks.OfType<MyObjectBuilder_VendingMachine>()
        )
            if (
                sourceMachines.TryGetValue(block.EntityId, out MyObjectBuilder_VendingMachine was)
                && rebuildsItems(block)
            )
            {
                block.PlayerItems = was.PlayerItems;
                kept.Add(block.EntityId);
            }
        return kept;
    }

    /// <summary>
    /// SE-2472: compares the source's autopilot settings on Remote Control blocks whose load throws them away.
    /// </summary>
    /// <remarks>
    /// A Remote Control keeps its autopilot (waypoints, flight mode, CollisionAvoidance, MinHeightAboveTerrain...)
    /// in a <c>MyAutopilotComponent</c>. The vanilla subtypes list that component in <c>EntityContainers.sbc</c>, so
    /// <c>InitComponents</c> creates it before <c>MyComponentContainer.Deserialize</c> hands it its builder. A modded
    /// subtype has no container entry: <c>Deserialize</c> creates the component itself and adds it right after, and
    /// <c>OnAddedToContainer</c> drops the builder. <c>MyRemoteControl.Init</c> then calls
    /// <c>InitWithOwnObjectBuilder</c>, which finds none and applies a new builder's defaults (CollisionAvoidance
    /// true, MinHeightAboveTerrain 25). So on such a block nothing of the component survives any load, a standalone
    /// restart included, and the target's values say nothing about the transfer. The live block is left alone.
    /// </remarks>
    /// <param name="loadResetsAutopilot">True for a block whose container definition does not create the component.</param>
    /// <returns>Entity ids of the blocks whose autopilot component was taken from the source.</returns>
    internal static List<long> KeepSourceAutopilot(
        MyObjectBuilder_EntityBase source,
        MyObjectBuilder_EntityBase imported,
        Func<MyObjectBuilder_RemoteControl, bool> loadResetsAutopilot
    )
    {
        List<long> kept = new List<long>();
        if (
            source is not MyObjectBuilder_CubeGrid sourceGrid
            || imported is not MyObjectBuilder_CubeGrid importedGrid
        )
            return kept;
        static MyObjectBuilder_ComponentContainer.ComponentData Autopilot(
            MyObjectBuilder_CubeBlock block
        ) =>
            block.ComponentContainer?.Components?.FirstOrDefault(data =>
                data.Component is MyObjectBuilder_AutopilotComponent
            );
        Dictionary<long, MyObjectBuilder_ComponentBase> sourceAutopilots = sourceGrid
            .CubeBlocks.OfType<MyObjectBuilder_RemoteControl>()
            .Where(block => block.EntityId != 0 && Autopilot(block) != null)
            .GroupBy(block => block.EntityId)
            .ToDictionary(group => group.Key, group => Autopilot(group.First()).Component);
        foreach (
            MyObjectBuilder_RemoteControl block in importedGrid.CubeBlocks.OfType<MyObjectBuilder_RemoteControl>()
        )
            if (
                Autopilot(block) is { } data
                && sourceAutopilots.TryGetValue(
                    block.EntityId,
                    out MyObjectBuilder_ComponentBase was
                )
                && loadResetsAutopilot(block)
            )
            {
                data.Component = was;
                kept.Add(block.EntityId);
            }
        return kept;
    }

    /// <summary>
    /// SE-2473: leaves out the blocks a mod added to an imported grid after the import activated it.
    /// </summary>
    /// <remarks>
    /// VCZ Elevator (3030780799) adds its button panel block from its update loop after every load, on a
    /// standalone server too. Such a block is at a position the source grid has no block at. It is left out only
    /// when the rest of the target grid has exactly as many blocks as the grid had when the import activated it,
    /// right after its Add and before any frame: then every extra block came later, from code running on this
    /// node. A block the import itself created beyond the source's raises the activated count, so nothing is
    /// left out and the count residual stays. A block the transfer lost is missing among the source's positions
    /// and stays a residual either way.
    /// </remarks>
    /// <param name="activatedBlocks">The grid's block count at activation; null for a grid this import did not create.</param>
    /// <returns>The Min position of every block left out.</returns>
    internal static List<SerializableVector3I> DropBlocksAddedAfterActivation(
        MyObjectBuilder_EntityBase source,
        MyObjectBuilder_EntityBase imported,
        int? activatedBlocks
    )
    {
        List<SerializableVector3I> dropped = new List<SerializableVector3I>();
        if (
            activatedBlocks == null
            || source is not MyObjectBuilder_CubeGrid sourceGrid
            || imported is not MyObjectBuilder_CubeGrid importedGrid
        )
            return dropped;
        HashSet<(int, int, int)> sourcePositions = sourceGrid
            .CubeBlocks.Select(block => (block.Min.X, block.Min.Y, block.Min.Z))
            .ToHashSet();
        List<MyObjectBuilder_CubeBlock> added = importedGrid
            .CubeBlocks.Where(block =>
                !sourcePositions.Contains((block.Min.X, block.Min.Y, block.Min.Z))
            )
            .ToList();
        if (added.Count == 0 || importedGrid.CubeBlocks.Count - added.Count != activatedBlocks)
            return dropped;
        importedGrid.CubeBlocks.RemoveAll(added.Contains);
        dropped.AddRange(added.Select(block => block.Min));
        return dropped;
    }
}
