using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Contracts;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.Game.World.Generator;
using VRage.Game.Entity;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// SE-2849: a request that moves money or items is refused before anything moves when it is made at a copy of a block
/// another node simulates (<see cref="UnitHolders.IsCopy"/>: a ghost, a shadow, a unit stopped for a flip). The money is
/// the cluster's and is really charged, while the offer, the listing, the items or the block it pays for end with the
/// copy. Without units the node doesn't have the block at all, so the answers are the game's for a missing block, or its
/// nearest one. The player tries again on the unit's node, which the body hops to by itself.
/// <para>
/// Inventory transfers and drops have their own patch (<see cref="GhostInventoryTransferPatch"/>). Docs/GhostGrids.md,
/// "Money and items at a ghost", lists what is refused and what isn't.
/// </para>
/// </summary>
internal static class GhostMoney
{
    internal static bool IsCopy(MyEntity entity) =>
        UnitHolders.IsCopy(entity as MyCubeGrid ?? (entity as MyCubeBlock)?.CubeGrid);

    /// <summary>What the request names to take from or give to: a grid, a block or the player's own body.</summary>
    internal static bool IsCopy(long entity) =>
        MyEntities.GetEntityById(entity) is { } target
        && (IsCopy(target) || CharacterUnits.InventoryFrozen(target));

    /// <summary>A player's store. An NPC station's stock belongs to the station, not to the block: it trades at a ghost
    /// as well.</summary>
    internal static bool IsStoreCopy(MyStoreBlock store) =>
        IsCopy(store)
        && MySession.Static.Factions.GetStationByGridId(store.CubeGrid.EntityId) == null;

    internal static bool Refused(MyEntity block, string request)
    {
        Console.WriteLine(
            "[ClusterPlugin] refused at a ghost: "
                + request
                + " block="
                + block.EntityId
                + " sender="
                + MyEventContext.Current.Sender.Value
        );
        return false;
    }

    internal static MethodBase Method(Type type, string name, int parameters)
    {
        // Several requests share their name with the client's sending overload.
        MethodInfo[] found = AccessTools
            .GetDeclaredMethods(type)
            .Where(x => x.Name == name && x.GetParameters().Length == parameters)
            .ToArray();
        return found.Length == 1
            ? found[0]
            : throw new MissingMethodException(type.Name + "." + name + ": " + found.Length);
    }
}

/// <summary>A mod's or plugin's post: the answer is the one for a start block that doesn't exist here.</summary>
[HarmonyPatch(
    typeof(MySessionComponentContractSystem),
    nameof(MySessionComponentContractSystem.AddContract),
    typeof(VRage.Game.ModAPI.IMyContract),
    typeof(long)
)]
internal static class GhostContractAddPatch
{
    private static bool Prefix(VRage.Game.ModAPI.IMyContract contract)
    {
        if (
            contract == null
            || MyEntities.GetEntityById(contract.StartBlockId) is not MyContractBlock block
            || !GhostMoney.IsCopy(block)
        )
            return true;
        return GhostMoney.Refused(block, "AddContract");
    }
}

/// <summary>The four kinds of contract a player posts at a contract block.</summary>
[HarmonyPatch]
internal static class GhostContractCreatePatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        new[] { "Deliver", "ObtainAndDeliver", "Repair", "Find" }.Select(kind =>
            GhostMoney.Method(typeof(MyContractBlock), "CreateCustomContract" + kind, 1)
        );

    private static bool Prefix(MyContractBlock __instance, MethodBase __originalMethod)
    {
        if (!GhostMoney.IsCopy(__instance))
            return true;
        MyMultiplayer.RaiseEvent(
            __instance,
            x => x.ReceiveCreateContractResult,
            MyContractCreationResults.Fail_BlockNotFound,
            MyEventContext.Current.Sender
        );
        return GhostMoney.Refused(__instance, __originalMethod.Name);
    }
}

/// <summary>The goods of an acquisition contract go into the end block's grid, or are taken from the named grid.</summary>
[HarmonyPatch(typeof(MyContractBlock), "FinishContract", typeof(long), typeof(long), typeof(long))]
internal static class GhostContractFinishPatch
{
    private static bool Prefix(MyContractBlock __instance, long targetEntityId)
    {
        if (!GhostMoney.IsCopy(__instance) && !GhostMoney.IsCopy(targetEntityId))
            return true;
        MyMultiplayer.RaiseEvent(
            __instance,
            x => x.ReceiveFinishContract,
            MyContractResults.Fail_CannotAccess,
            MyEventContext.Current.Sender
        );
        return GhostMoney.Refused(__instance, "FinishContract");
    }
}

/// <summary>A listing costs its owner a fee and would be gone with the copy.</summary>
[HarmonyPatch]
internal static class GhostStoreListingPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return GhostMoney.Method(typeof(MyStoreBlock), "CreateNewOffer", 4);
        yield return GhostMoney.Method(typeof(MyStoreBlock), "CreateNewOrder", 3);
    }

    private static bool Prefix(MyStoreBlock __instance, MethodBase __originalMethod)
    {
        if (!GhostMoney.IsCopy(__instance))
            return true;
        if (__originalMethod.Name == "CreateNewOffer")
            MyMultiplayer.RaiseEvent(
                __instance,
                x => x.OnCreateNewOfferResult,
                MyStoreCreationResult.Error,
                MyEventContext.Current.Sender
            );
        else
            MyMultiplayer.RaiseEvent(
                __instance,
                x => x.OnCreateNewOrderResult,
                MyStoreCreationResult.Error,
                MyEventContext.Current.Sender
            );
        return GhostMoney.Refused(__instance, __originalMethod.Name);
    }
}

/// <summary>
/// A purchase, sale or cash transaction. Bought goods and withdrawn cash go into the named inventory, sold goods into the
/// store's grid. A cash machine keeps nothing, so only the inventory counts for it.
/// </summary>
[HarmonyPatch]
internal static class GhostStoreTradePatch
{
    [HarmonyPatch(
        typeof(MyStoreBlock),
        "BuyItem",
        typeof(long),
        typeof(int),
        typeof(long),
        typeof(double)
    )]
    [HarmonyPrefix]
    private static bool Buy(MyStoreBlock __instance, long id, int amount, long targetEntityId)
    {
        if (!GhostMoney.IsStoreCopy(__instance) && !GhostMoney.IsCopy(targetEntityId))
            return true;
        __instance.SendBuyItemResult(id, amount, MyStoreBuyItemResults.WrongInventory);
        return GhostMoney.Refused(__instance, "BuyItem");
    }

    [HarmonyPatch(
        typeof(MyStoreBlock),
        "SellItem",
        typeof(long),
        typeof(int),
        typeof(long),
        typeof(double)
    )]
    [HarmonyPrefix]
    private static bool Sell(MyStoreBlock __instance, long id, int amount, long sourceEntityId)
    {
        if (!GhostMoney.IsStoreCopy(__instance) && !GhostMoney.IsCopy(sourceEntityId))
            return true;
        __instance.SendSellItemResult(id, amount, MyStoreSellItemResults.ItemNotFound);
        return GhostMoney.Refused(__instance, "SellItem");
    }

    [HarmonyPatch(typeof(MyStoreBlock), "ChangeBalance", typeof(int), typeof(long))]
    [HarmonyPrefix]
    private static bool Cash(MyStoreBlock __instance, long targetEntityId)
    {
        if (!GhostMoney.IsCopy(targetEntityId))
            return true;
        MyMultiplayer.RaiseEvent(
            __instance,
            x => x.OnChangeBalanceResult,
            MyStoreBuyItemResults.WrongInventory,
            MyEventContext.Current.Sender
        );
        return GhostMoney.Refused(__instance, "ChangeBalance");
    }
}

/// <summary>
/// Building on a ghost takes the player's components for a block the owner never gets: placed, welded from a projection,
/// or welded on (hand tool, ship welder, the client's stockpile request). No answer, as for a block that doesn't fit.
/// </summary>
[HarmonyPatch]
internal static class GhostBuildPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return GhostMoney.Method(typeof(MyCubeGrid), "BuildBlocksRequest", 5);
        yield return GhostMoney.Method(typeof(MyCubeGrid), "BuildBlocksAreaRequest", 6);
        yield return GhostMoney.Method(typeof(MyCubeGrid), "BuildBlockRequestInternal", 8);
    }

    private static bool Prefix(MyCubeGrid __instance) => !GhostMoney.IsCopy(__instance);
}

[HarmonyPatch(typeof(MySlimBlock), nameof(MySlimBlock.MoveItemsToConstructionStockpile))]
internal static class GhostWeldPatch
{
    private static bool Prefix(MySlimBlock __instance) => !GhostMoney.IsCopy(__instance.CubeGrid);
}
