using System.Collections.Concurrent;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;

namespace ClusterPlugin;

public static class MyCharacterPatch
{
    public static void Install() => MyCharacterSeams.ClusterCharacterLoaded = CharacterLoaded;

    /// <summary>
    /// Puts a loaded body back into its owner's saved set. Vanilla carries that set in the identity's
    /// own object builder, but a cluster checkpoint is written by the World Authority, which hosts no
    /// character: the set arrives empty, MySpaceRespawnComponent.TryFindExistingCharacter finds nothing
    /// and the rejoining player spawns a second body next to the one they left. The body itself names
    /// its owner (OwningPlayerIdentityId) and its entity id survives both saves and partition imports,
    /// so the node that loads it can restore the link on its own. A ghost character is another node's body and
    /// is left out. A body can load before its owner's identity reached this node: it waits in <see cref="Unlinked"/>.
    /// </summary>
    public static void CharacterLoaded(MyCharacter character, long ownerIdentityId)
    {
        if (!Sync.IsServer || ownerIdentityId == 0 || GhostCharacters.Creating)
            return;
        MyIdentity identity = MySession.Static?.Players?.TryGetIdentity(ownerIdentityId);
        if (identity == null)
            Unlinked[character] = ownerIdentityId;
        else
            identity.ClusterAdoptSavedCharacter(character);
    }

    /// <summary>
    /// The loaded bodies whose owner has no identity on this node, with the owner's id. After a cluster start a ship
    /// can load before the World Authority's identity list arrives, and applying the list replaces an identity that
    /// differs. Without this the owner got the respawn screen while the body sat in the ship.
    /// </summary>
    private static readonly ConcurrentDictionary<MyCharacter, long> Unlinked = new();

    /// <summary>Keeps the bodies of an identity about to be removed, for the one that replaces it.</summary>
    public static void IdentityRemoving(MyIdentity identity)
    {
        foreach (long body in identity.SavedCharacters)
            if (MyEntities.GetEntityById(body) is MyCharacter character)
                Unlinked[character] = identity.IdentityId;
    }

    public static void IdentityCreated(MyIdentity identity)
    {
        foreach ((MyCharacter character, long owner) in Unlinked)
        {
            if (owner != identity.IdentityId && !character.Closed)
                continue;
            Unlinked.TryRemove(character, out long _);
            if (!character.Closed)
                identity.ClusterAdoptSavedCharacter(character);
        }
    }
}
