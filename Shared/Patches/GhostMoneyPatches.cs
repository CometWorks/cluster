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
using SpaceEngineers.Game.EntityComponents.Blocks;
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

    /// <summary>A copy of a player's store or contract block. What an NPC station's block trades belongs to the station,
    /// not to the block: nothing is lost with the copy, so it works at a ghost as well.</summary>
    internal static bool IsPlayersCopy(MyCubeBlock block) =>
        IsCopy(block)
        && MySession.Static.Factions.GetStationByGridId(block.CubeGrid.EntityId) == null;

    private const double TellMs = 3000;

    private static readonly Dictionary<ulong, double> Told = new Dictionary<ulong, double>();

    /// <summary>Game thread: logs the refusal and tells the player, at most every 3 s. Returns false, the prefix's
    /// answer. A mod's or plugin's call has no sender and only its log line.</summary>
    internal static bool Refused(MyEntity entity, string request)
    {
        ulong client = MyEventContext.Current.Sender.Value;
        Console.WriteLine(
            "[ClusterPlugin] refused at a ghost: "
                + request
                + " entity="
                + entity.EntityId
                + " client="
                + client
        );
        double now = ClusterRuntime.LocalMilliseconds;
        if (client == 0 || Told.TryGetValue(client, out double told) && now - told < TellMs)
            return false;
        Told[client] = now;
        long identity = MySession.Static?.Players?.TryGetIdentityId(client) ?? 0;
        if (identity != 0)
            Sandbox.Game.MyVisualScriptLogicProvider.ShowNotification(
                "That grid is on another server right now, so nothing was done. Try again in a moment.",
                2500,
                "White",
                identity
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

/// <summary>An offer ends with the copy, but the new owner still offers it: a deletion here would refund its reward and
/// leave it there, and an acceptance would take the collateral for it.</summary>
[HarmonyPatch]
internal static class GhostContractOfferPatch
{
    // Before the ledger's own prefix (MyContractBlockPatch), which starts the acceptance at the World Authority.
    [HarmonyPatch(typeof(MyContractBlock), "AcceptContract", typeof(long), typeof(long))]
    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    private static bool Accept(MyContractBlock __instance)
    {
        if (!GhostMoney.IsPlayersCopy(__instance))
            return true;
        MyMultiplayer.RaiseEvent(
            __instance,
            x => x.ReceiveAcceptContract,
            MyContractResults.Fail_CannotAccess,
            MyEventContext.Current.Sender
        );
        return GhostMoney.Refused(__instance, "AcceptContract");
    }

    [HarmonyPatch(typeof(MyContractBlock), "DeleteCustomContract", typeof(long))]
    [HarmonyPrefix]
    private static bool Delete(MyContractBlock __instance)
    {
        if (!GhostMoney.IsCopy(__instance))
            return true;
        MyMultiplayer.RaiseEvent(
            __instance,
            x => x.ReceiveDeleteCustomContractResult,
            false,
            MyEventContext.Current.Sender
        );
        return GhostMoney.Refused(__instance, "DeleteCustomContract");
    }
}

/// <summary>The goods of an acquisition contract go into the end block's grid, or are taken from the named grid.</summary>
[HarmonyPatch(typeof(MyContractBlock), "FinishContract", typeof(long), typeof(long), typeof(long))]
internal static class GhostContractFinishPatch
{
    private static bool Prefix(MyContractBlock __instance, long targetEntityId)
    {
        if (!GhostMoney.IsPlayersCopy(__instance) && !GhostMoney.IsCopy(targetEntityId))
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

/// <summary>A listing taken back at a copy stays at the owner.</summary>
[HarmonyPatch(typeof(MyStoreBlock), "CancelStoreItemServer", typeof(long))]
internal static class GhostStoreCancelPatch
{
    private static bool Prefix(MyStoreBlock __instance)
    {
        if (!GhostMoney.IsCopy(__instance))
            return true;
        MyMultiplayer.RaiseEvent(
            __instance,
            x => x.OnCancelStoreItemResult,
            false,
            MyEventContext.Current.Sender
        );
        return GhostMoney.Refused(__instance, "CancelStoreItemServer");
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
        if (!GhostMoney.IsPlayersCopy(__instance) && !GhostMoney.IsCopy(targetEntityId))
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
        if (!GhostMoney.IsPlayersCopy(__instance) && !GhostMoney.IsCopy(sourceEntityId))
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

/// <summary>A zone switched on at a copy would take the copy's chips and exist on this node only.</summary>
[HarmonyPatch(
    typeof(MySafeZoneComponent),
    nameof(MySafeZoneComponent.OnSafezoneCreateRemove),
    typeof(bool)
)]
internal static class GhostSafeZonePatch
{
    private static bool Prefix(MySafeZoneComponent __instance) =>
        !GhostMoney.IsCopy(__instance.m_parentBlock)
        || GhostMoney.Refused(__instance.m_parentBlock, "OnSafezoneCreateRemove");
}

/// <summary>
/// The game refuses to place blocks on a grid that isn't <c>Editable</c>, as no ghost is, but says nothing: this tells
/// the player. A copy that is still editable (a parked unit) is refused here.
/// </summary>
[HarmonyPatch]
internal static class GhostBuildPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return GhostMoney.Method(typeof(MyCubeGrid), "BuildBlocksRequest", 5);
        yield return GhostMoney.Method(typeof(MyCubeGrid), "BuildBlocksAreaRequest", 6);
    }

    private static bool Prefix(MyCubeGrid __instance, MethodBase __originalMethod) =>
        !GhostMoney.IsCopy(__instance) || GhostMoney.Refused(__instance, __originalMethod.Name);
}

/// <summary>
/// Hand tools and ship tools. Welding takes components for a block the owner never gets, the block's stockpile and a
/// ground block's components would be handed out while the owner's block keeps them. The game's grinders already pass a
/// grid that isn't <c>Editable</c>; its welders and the projector don't look. Called many times a second: no line.
/// </summary>
[HarmonyPatch]
internal static class GhostToolPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return GhostMoney.Method(
            typeof(MySlimBlock),
            nameof(MySlimBlock.MoveItemsToConstructionStockpile),
            1
        );
        yield return GhostMoney.Method(
            typeof(MySlimBlock),
            nameof(MySlimBlock.MoveItemsFromConstructionStockpile),
            2
        );
        yield return GhostMoney.Method(
            typeof(MySlimBlock),
            nameof(MySlimBlock.MoveUnneededItemsFromConstructionStockpile),
            1
        );
        yield return GhostMoney.Method(
            typeof(MySlimBlock),
            nameof(MySlimBlock.IncreaseMountLevel),
            8
        );
        yield return GhostMoney.Method(
            typeof(MySlimBlock),
            nameof(MySlimBlock.DecreaseMountLevel),
            5
        );
    }

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(MySlimBlock __instance) => !GhostMoney.IsCopy(__instance.CubeGrid);
}

/// <summary>A block welded from a projection: the projector's only way to build.</summary>
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.BuildBlockRequestInternal))]
internal static class GhostProjectionPatch
{
    private static bool Prefix(MyCubeGrid __instance) => !GhostMoney.IsCopy(__instance);
}

/// <summary>
/// A change of owner or sharing at a copy: the blocks of a copy leave the request, the others are changed. The next
/// state from the owning node says nothing about a change made here only.
/// </summary>
[HarmonyPatch]
internal static class GhostOwnerPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return GhostMoney.Method(typeof(MyCubeGrid), "AddChangeOwnersRequestServerside", 2);
        yield return GhostMoney.Method(typeof(MyCubeGrid), "OnChangeShareRequest", 2);
    }

    private static void Prefix(
        List<MyCubeGrid.MySingleOwnershipRequest> requests,
        MethodBase __originalMethod
    )
    {
        MyEntity copy = null;
        requests?.RemoveAll(request =>
        {
            if (!GhostMoney.IsCopy(request.BlockId))
                return false;
            copy = MyEntities.GetEntityById(request.BlockId);
            return true;
        });
        if (copy != null)
            GhostMoney.Refused(copy, __originalMethod.Name);
    }
}

/// <summary>The answer to an offered block whose grid is a copy by now. The offer stays, for the way back.</summary>
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.OnChangeOwnersRequestConfirmation))]
internal static class GhostOwnerConfirmPatch
{
    private static bool Prefix(long gridId, bool confirmation) =>
        !confirmation
        || !GhostMoney.IsCopy(gridId)
        || GhostMoney.Refused(
            MyEntities.GetEntityById(gridId),
            "OnChangeOwnersRequestConfirmation"
        );
}

/// <summary>An offered block can change hands while the offer waits: only what is still the sender's is handed over.</summary>
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.OnChangeOwnersRequestConfirmation))]
internal static class StaleOwnerOfferPatch
{
    private static void Prefix(Guid requestBatchGuid, long gridId) =>
        MySession.Static.OwnershipChangeRequests.RemoveAll(offer =>
            offer.BatchGuid == requestBatchGuid
            && offer.GridId == gridId
            && MyEntities.GetEntityById(offer.BlockId) is MyCubeBlock block
            && block.OwnerId != 0
            && block.OwnerId != MySession.Static.Players.TryGetIdentityId(offer.Sender)
            && !MySession
                .Static.GetUserAllowedAdminSettings(offer.Sender)
                .HasFlag(AdminSettingsEnum.UseTerminals)
        );
}
