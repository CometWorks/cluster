using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// The World Authority's choice of one character per identity (WorldAuthority.md §5.5), kept free of game types so
/// Test/CharacterElection can run it without the game.
/// </summary>
internal static class CharacterElection
{
    internal sealed record Body(string Node, long EntityId, bool Dead, bool Current);

    /// <summary>
    /// The identity's character, and the bodies to despawn as duplicates.
    /// </summary>
    /// <remarks>
    /// A living body wins over a dead one, then the body the player controls, then the registered one, then the
    /// newest. A dead body is a corpse, never a duplicate: vanilla keeps it next to the respawned character until its
    /// looting timer (30 s for the astronaut) closes it; the items went into a backpack at the death. SE-2341:
    /// despawning it closed the corpse as soon as the new body was reported on the same node, and where the corpse
    /// stayed registered (its node still had it as the identity's character) the living body lost the election and
    /// was ordered despawned instead, which only the player's control of it stopped.
    /// </remarks>
    internal static (Body Elected, Body[] Despawn) Elect(
        IReadOnlyCollection<Body> bodies,
        long registeredEntityId
    )
    {
        List<Body> pool = bodies.Where(body => !body.Dead).ToList();
        if (pool.Count == 0)
            pool = bodies.ToList();
        // The body the player controls wins over a merely registered one. Registered-first alone elected a body
        // recovered from a save over the one its player had just rejoined in (w32 2026-09-25 21:45, pilot-85).
        // Registered still breaks ties, which keeps a handover (same entity id on both sides) re-electing the same
        // body.
        List<Body> candidates = pool.Where(body => body.Current).ToList();
        if (candidates.Count == 0)
            candidates = pool;
        // Nothing registered survives: adopt the newest body. Ties break on the entity id so two nodes reporting in
        // either order elect the same one.
        Body elected =
            candidates.FirstOrDefault(body =>
                registeredEntityId != 0 && body.EntityId == registeredEntityId
            ) ?? candidates.OrderByDescending(body => body.EntityId).First();
        return (
            elected,
            bodies.Where(body => body.EntityId != elected.EntityId && !body.Dead).ToArray()
        );
    }
}
