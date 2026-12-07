using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders.Definitions;
using Sandbox.Game.Contracts;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game.ObjectBuilders.Components.Contracts;
using VRage.ObjectBuilders.Private;

namespace ClusterPlugin;

/// <summary>
/// SE-1923: a courier's package survives a recovery from a player save older than the acceptance.
/// <para>
/// Vanilla puts the delivery package into the accepting character's inventory when it activates the contract
/// (<c>MyContract.ActivateConditionDeliverPackage</c>). The World Authority keeps the paid acceptance, but the character
/// is saved with its partition, so a node that dies before its next save restores the character without the package,
/// and the courier can never be delivered. The World Authority records when each acceptance was granted, on the cluster
/// clock of the node that granted it (a later time when that is unknown), and publishes it with the ledger. A node that
/// recovers a character from a save captured before that time, for a package contract still Active, unfinished and held
/// by that player, gives the character the package again if its inventory has none.
/// </para>
/// <para>
/// A save captured after the grant is left as it is, whatever the player did with the package: put away in a container,
/// handed over or delivered. Each recovery checks again, so a second rollback restores it again, never a second copy into
/// one inventory. A package the player moved out of the character after the grant and before the saved state, into a
/// container whose own partition was saved meanwhile, comes back once more; delivering either one settles the contract
/// once.
/// </para>
/// </summary>
internal static partial class ContractLedger
{
    private const double RecoveredCharacterWaitMilliseconds = 120000;

    private sealed record RecoveredCharacter(
        long Identity,
        long Entity,
        long SavedClusterTime,
        double Since
    );

    // Regular node, game thread: characters loaded from recovery saves, until they are checked.
    private static readonly List<RecoveredCharacter> RecoveredCharacters = new();

    // Regular node: acceptance times (cluster milliseconds) of the published ledger; null before the first snapshot.
    private static Dictionary<long, long> m_granted;

    /// <summary>PartitionPersistence.LoadRecovery, game thread: a character read from a save with this capture time.</summary>
    internal static void CharacterRecovered(long identity, long entity, long savedClusterTime)
    {
        if (!RegularNode || identity == 0 || savedClusterTime <= 0)
            return;
        RecoveredCharacters.RemoveAll(seen => seen.Entity == entity);
        RecoveredCharacters.Add(
            new RecoveredCharacter(
                identity,
                entity,
                savedClusterTime,
                ClusterRuntime.LocalMilliseconds
            )
        );
    }

    /// <summary>Regular node, game thread: checks the recovered characters once the character and the ledger are here.</summary>
    private static void RestorePackages()
    {
        if (RecoveredCharacters.Count == 0)
            return;
        Dictionary<long, long> granted = m_granted;
        MySessionComponentContractSystem system = System;
        if (granted == null || system == null)
            return;
        double now = ClusterRuntime.LocalMilliseconds;
        foreach (RecoveredCharacter recovered in RecoveredCharacters.ToArray())
        {
            var character = MyEntities.GetEntityById(recovered.Entity) as MyCharacter;
            if (character == null || character.MarkedForClose)
            {
                // Staged recovery adds entities over the next updates; a body screened out never comes.
                if (now - recovered.Since > RecoveredCharacterWaitMilliseconds)
                    RecoveredCharacters.Remove(recovered);
                continue;
            }
            RecoveredCharacters.Remove(recovered);
            if (character.IsDead || character.GetPlayerIdentityId() != recovered.Identity)
                continue;
            foreach (MyContract contract in system.m_activeContracts.Values)
                if (
                    contract.State == MyContractStateEnum.Active
                    && contract.Owners.Count > 0
                    && contract.Owners[0] == recovered.Identity
                    && contract.ContractCondition
                        is MyContractConditionDeliverPackage { IsFinished: false } condition
                    && contract is not MyContractDeliver { UseExternalItem: true }
                    && granted.TryGetValue(contract.Id, out long grantedAt)
                    && PackageLost(grantedAt, recovered.SavedClusterTime)
                )
                    RestorePackage(character, contract, condition, grantedAt, recovered);
        }
    }

    /// <summary>The save was captured before the grant: the character in it never held the package.</summary>
    internal static bool PackageLost(long grantedClusterTime, long savedClusterTime) =>
        grantedClusterTime > 0 && savedClusterTime > 0 && savedClusterTime < grantedClusterTime;

    private static void RestorePackage(
        MyCharacter character,
        MyContract contract,
        MyContractConditionDeliverPackage condition,
        long grantedAt,
        RecoveredCharacter recovered
    )
    {
        var inventory = character.GetInventory();
        if (inventory == null)
            return;
        if (
            inventory
                .GetItems()
                .Any(item =>
                    item.Content is MyObjectBuilder_Package package
                    && package.ContractId == contract.Id
                    && package.ContractConditionId == condition.Id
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
                + recovered.SavedClusterTime
                + " added="
                + added
        );
    }
}
