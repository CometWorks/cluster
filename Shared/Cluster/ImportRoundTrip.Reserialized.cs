using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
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
    /// Puts back the mod storage values the entity held before the gate serialized it.
    /// </summary>
    /// <remarks>
    /// Mods write their runtime state into <c>MyModStorageComponent</c> from
    /// <c>MyGameLogicComponent.IsSerialized</c>, which <c>GetObjectBuilder</c> calls. WeaponCore
    /// (<c>CompData.Save</c>) and Defense Shields (<c>EmitterState.SaveState</c>) do, and both reset that state
    /// when a block loads: WeaponCore's <c>ResetToFreshLoadState</c> clears heat, reload ids and revisions,
    /// a Defense Shields emitter's <c>StorageSetup</c> clears Suspend, Mode and BoundingRange. The gate's
    /// <c>GetObjectBuilder</c> on the target therefore writes the freshly loaded state over the storage the
    /// import restored, and a save and reload of the same grid on one server does the same. What the import
    /// carried is the storage as loaded, so that is what is compared. A value the import lost differs
    /// before the serialization too and stays a residual.
    /// </remarks>
    /// <param name="loaded">Storage per entity id (the entity itself and its blocks) read before serializing.</param>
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
}
