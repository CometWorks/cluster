using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders.Definitions;
using Sandbox.Game;
using Sandbox.Game.Contracts;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.ObjectBuilders.Components.Contracts;
using VRage.ObjectBuilders.Private;

namespace ClusterPlugin;

/// <summary>
/// SE-1923: a courier's package survives a recovery from a player save older than the acceptance.
/// <para>
/// Vanilla puts the delivery package into the accepting character's inventory when it activates the contract
/// (<c>MyContract.ActivateConditionDeliverPackage</c>). The World Authority keeps the paid acceptance, but the character
/// is saved with its unit, so a node that dies before its next save restores the character without the package,
/// and the courier can never be delivered. The World Authority records when each acceptance was granted, on the cluster
/// clock of the node that granted it (a later time when that is unknown), and publishes it with the ledger. A node that
/// recovers a character from a save captured before that time, for a package contract still Active, unfinished and held
/// by that player, gives the character the package again if its inventory has none.
/// </para>
/// <para>
/// A save captured after the grant is left as it is, whatever the player did with the package: put away in a container,
/// handed over or delivered. Each recovery checks again, so a second rollback restores it again, never a second copy into
/// one inventory or beside one in a container on the node. A package the player moved after the grant into a container on
/// another node, whose own unit was saved meanwhile, comes back once more; delivering either one settles the contract
/// once.
/// </para>
/// </summary>
internal static partial class ContractLedger
{
    private const double RecoveredCharacterWaitMilliseconds = 120000;

    private sealed record RecoveredCharacter(
        long Identity,
        long Entity,
        long SavedTicks, // UTC
        double Since
    );

    // Regular node, game thread: characters loaded from recovery saves, until they are checked.
    private static readonly List<RecoveredCharacter> RecoveredCharacters = new();

    // Regular node: acceptance times (cluster milliseconds) of the published ledger; null before the first snapshot.
    private static Dictionary<long, long> m_granted;

    /// <summary>Game thread: this body was just built. <paramref name="savedTicks"/>: the UTC ticks of the save it came
    /// from; 0 for a body as it is now (a hop), which ends the check of an older copy.</summary>
    internal static void CharacterBuilt(MyObjectBuilder_Character body, long savedTicks)
    {
        RecoveredCharacters.RemoveAll(seen => seen.Entity == body.EntityId);
        if (RegularNode && savedTicks > 0 && body.OwningPlayerIdentityId is long identity)
            RecoveredCharacters.Add(
                new(identity, body.EntityId, savedTicks, ClusterRuntime.LocalMilliseconds)
            );
    }

    /// <summary>The cluster time of a save, from its UTC ticks. The Gateway keeps the cluster clock at wall pace, but
    /// it stands still while the whole cluster is down: a save from before that comes out too old, never too new.</summary>
    internal static long SavedClusterTime(long savedTicks, long nowTicks, long nowClusterTime) =>
        Math.Max(1, nowClusterTime - (nowTicks - savedTicks) / TimeSpan.TicksPerMillisecond);

    /// <summary>Regular node, game thread: checks the recovered characters once the character and the ledger are here.</summary>
    private static void RestorePackages()
    {
        if (RecoveredCharacters.Count == 0)
            return;
        Dictionary<long, long> granted = m_granted;
        MySessionComponentContractSystem system = System;
        long clusterTime = ClusterRuntime.CatalogClusterMilliseconds();
        if (granted == null || system == null || clusterTime == 0)
            return;
        double now = ClusterRuntime.LocalMilliseconds;
        foreach (RecoveredCharacter recovered in RecoveredCharacters.ToArray())
        {
            var character = MyEntities.GetEntityById(recovered.Entity) as MyCharacter;
            if (character == null || character.MarkedForClose)
            {
                // A body that could not be built never comes.
                if (now - recovered.Since > RecoveredCharacterWaitMilliseconds)
                    RecoveredCharacters.Remove(recovered);
                continue;
            }
            RecoveredCharacters.Remove(recovered);
            if (character.IsDead || character.GetPlayerIdentityId() != recovered.Identity)
                continue;
            long saved = SavedClusterTime(recovered.SavedTicks, DateTime.UtcNow.Ticks, clusterTime);
            foreach (MyContract contract in system.m_activeContracts.Values)
                if (
                    contract.State == MyContractStateEnum.Active
                    && contract.Owners.Count > 0
                    && contract.Owners[0] == recovered.Identity
                    && contract.ContractCondition
                        is MyContractConditionDeliverPackage { IsFinished: false } condition
                    && contract is not MyContractDeliver { UseExternalItem: true }
                    && granted.TryGetValue(contract.Id, out long grantedAt)
                    && PackageLost(grantedAt, saved)
                )
                    RestorePackage(character, contract, condition, grantedAt, saved, recovered);
        }
    }

    /// <summary>The save was captured before the grant: the character in it never held the package.</summary>
    internal static bool PackageLost(long grantedClusterTime, long savedClusterTime) =>
        grantedClusterTime > 0 && savedClusterTime > 0 && savedClusterTime < grantedClusterTime;

    private static bool HasPackage(
        MyInventory inventory,
        MyContractConditionDeliverPackage condition
    ) =>
        inventory
            ?.GetItems()
            .Any(item =>
                item.Content is MyObjectBuilder_Package package
                && package.ContractId == condition.ContractId
                && package.ContractConditionId == condition.Id
            ) == true;

    private static void RestorePackage(
        MyCharacter character,
        MyContract contract,
        MyContractConditionDeliverPackage condition,
        long grantedAt,
        long saved,
        RecoveredCharacter recovered
    )
    {
        var inventory = character.GetInventory();
        if (inventory == null)
            return;
        // In the character, or put away in a container here: a save from before a stop of the whole cluster reads as
        // older than it is.
        if (
            HasPackage(inventory, condition)
            || MyEntities
                .GetEntities()
                .OfType<MyCubeGrid>()
                .SelectMany(grid => grid.GetFatBlocks())
                .Any(block =>
                    Enumerable
                        .Range(0, block.InventoryCount)
                        .Any(index => HasPackage(block.GetInventory(index), condition))
                )
        )
            return;
        // As MyContract.ActivateConditionDeliverPackage creates it.
        var restored = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Package>(
            "Package"
        );
        restored.ContractConditionId = condition.Id;
        restored.ContractId = contract.Id;
        bool added = inventory.AddItems(1, restored);
        Console.WriteLine(
            "[ClusterPlugin] contract_package_restored id="
                + contract.Id
                + " identity="
                + recovered.Identity
                + " character="
                + recovered.Entity
                + " granted="
                + grantedAt
                + " saved="
                + saved
                + " added="
                + added
        );
    }
}
