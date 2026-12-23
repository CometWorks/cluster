using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: blasts and characters on foot. A character of another node is a ghost character here
/// (<see cref="GhostCharacters"/>), which takes no damage. Its own node applies the blast to the body, so the node of
/// every ghost character in sight of an explosion gets the explosion (<see cref="BodyNodes"/>), as the node of a
/// ghost grid does. There the attacker's entity is missing, so the player the kill counts for is told with the
/// explosion and stands in for the game's faction rule, the friendly fire setting, the reputation loss and the
/// kill's event (<see cref="BodyDamage"/>, <see cref="BodyDamaged"/>). A missile with a health pool goes on through
/// a ghost its contact damage kills, as through a body (<see cref="MissilePasses"/>).
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>Explosion center -> the identity of the player a kill by it counts for, when the owner entity is
    /// on another node. Taken out by the blast's damage pass.</summary>
    private static readonly ConcurrentDictionary<Vector3D, (long Player, long Ms)> BlastPlayers =
        new();

    // Game thread, while one explosion's damage pass runs: the told player, and whether the friendly fire setting
    // protects that player's allies on foot.
    private static long m_blastPlayer;
    private static bool m_blastSpares;

    /// <summary>Game thread: the missile that went through a ghost last, and that ghost.</summary>
    private static (long Missile, long Ghost) m_passed;
    private static long m_bodyNodes,
        m_bodyCredits,
        m_bodySpared,
        m_ghostsPassed;

    /// <summary>In <c>GET /cluster/ghost-missiles</c>: explosions sent for a ghost character's node alone, kills
    /// counted for a told player, damage the game's rules between players held back, and ghosts a missile with a
    /// health pool went through.</summary>
    private static object BodyBlastStatus() =>
        new
        {
            nodes = Interlocked.Read(ref m_bodyNodes),
            credits = Interlocked.Read(ref m_bodyCredits),
            spared = Interlocked.Read(ref m_bodySpared),
            ghostsPassed = Interlocked.Read(ref m_ghostsPassed),
        };

    private static void BodyBlastReset()
    {
        Interlocked.Exchange(ref m_bodyNodes, 0);
        Interlocked.Exchange(ref m_bodyCredits, 0);
        Interlocked.Exchange(ref m_bodySpared, 0);
        Interlocked.Exchange(ref m_ghostsPassed, 0);
    }

    /// <summary>Game thread: adds the nodes of the ghost characters within <paramref name="range"/> of an explosion.
    /// The ghosts decide and not the Registry's body places: the Registry lists a body for this node while it is
    /// within <c>ghostCharacter.rangeMeters</c> of one of the node's players or units, which is where the node's
    /// explosions are, the ghost is where this node's clients see the body, a few frames old, and the Registry's
    /// place is a second old and is not sent to the nodes. The receiver measures the damage on the body itself, so
    /// the choice only has to find the node.</summary>
    private static void BodyNodes<T>(Vector3D center, double range, Dictionary<string, T> targets)
    {
        foreach (GhostCharacters.GhostInfo body in GhostCharacters.All())
            if (
                !targets.ContainsKey(body.Node)
                && MyEntities.TryGetEntityById(body.Entity, out MyEntity ghost)
                && !ghost.MarkedForClose
                && ghost.PositionComp.WorldAABB.Distance(center) <= range
            )
            {
                targets[body.Node] = default;
                Interlocked.Increment(ref m_bodyNodes);
            }
    }

    /// <summary>The hit entity's id for another node: a ghost character is the body on its own node.</summary>
    private static long HitId(MyEntity hit) =>
        GhostCharacters.TryGhost(hit, out GhostCharacters.GhostInfo body)
            ? body.Character
            : hit?.EntityId ?? 0;

    /// <summary>True when the game would count a kill by this explosion for a player: its owner is a character with a
    /// player, as the owner of a missile's explosion is, or was one on the node the missile came from. A warhead's
    /// owner is its block, which counts for nobody.</summary>
    private static bool Credited(MyEntity owner, Vector3D center) =>
        owner is MyCharacter body
            ? MyPlayer.GetPlayerFromCharacter(body) != null
            : owner == null && BlastPlayers.ContainsKey(center);

    private static void BodyCredit(Vector3D center, long player)
    {
        if (BlastPlayers.Count > 256)
            foreach ((Vector3D old, (long _, long ms)) in BlastPlayers)
                if (Environment.TickCount64 - ms > 10_000)
                    BlastPlayers.TryRemove(old, out _);
        BlastPlayers[center] = (player, Environment.TickCount64);
    }

    /// <summary>Game thread (MyExplosion.ApplyVolumetricExplosion prefix and finalizer).</summary>
    internal static void BodyBlastBegin(ref MyExplosionInfo info)
    {
        m_blastPlayer = 0;
        if (
            BlastPlayers.TryRemove(info.ExplosionSphere.Center, out (long Player, long Ms) told)
            && info.OwnerEntity == null
        )
        {
            m_blastPlayer = told.Player;
            m_blastSpares =
                !MySession.Static.Settings.EnableFriendlyFire && !info.IgnoreFriendlyFireSetting;
        }
    }

    internal static void BodyBlastEnd() => m_blastPlayer = 0;

    /// <summary>Game thread (MyCharacter.DoDamage prefix): a blast whose shooter is on another node is about to
    /// damage a body of this node. False when the game would give no damage with the shooter here: an ally on foot
    /// under the friendly fire setting (a seated one is not protected by it), the shooter under the same setting, or
    /// a member of the victim's faction with its friendly fire off. <paramref name="counts"/> says that a kill
    /// counts for the told player: the "killed by unknown" handlers are then taken off until
    /// <see cref="BodyDamaged"/> puts them back. A shooter's own blast counts for nobody in the game.</summary>
    internal static bool BodyDamage(
        MyCharacter victim,
        MyStringHash type,
        out (bool Counts, Action<long> Unknown) held
    )
    {
        held = default;
        if (
            m_blastPlayer == 0
            || type != MyDamageType.Explosion
            || GhostCharacters.IsGhost(victim)
            || MySession.Static?.Factions is not { } factions
        )
            return true;
        long identity = victim.GetPlayerIdentityId();
        bool self = identity == m_blastPlayer;
        bool spared = self
            ? !MySession.Static.Settings.EnableFriendlyFire
            : m_blastSpares
                && victim.UsingEntity is not MyCockpit
                && MyIDModule.GetRelationPlayerPlayer(m_blastPlayer, identity)
                    == MyRelationsBetweenPlayers.Allies
                || MyPlayer.GetPlayerFromCharacter(victim) != null
                    && factions.TryGetPlayerFaction(identity)
                        is MyFaction { EnableFriendlyFire: false } own
                    && own.IsMember(m_blastPlayer);
        if (spared)
        {
            Interlocked.Increment(ref m_bodySpared);
            return false;
        }
        if (self)
            return true;
        held = (true, factions.PlayerKilledByUnknown);
        factions.PlayerKilledByUnknown = null;
        return true;
    }

    /// <summary>Game thread (MyCharacter.DoDamage finalizer after <see cref="BodyDamage"/> took the handlers off):
    /// puts them back and does what the game does at a kill when the attacker's player is here.</summary>
    internal static void BodyDamaged(MyCharacter victim, bool damaged, Action<long> unknown)
    {
        MyFactionCollection factions = MySession.Static.Factions;
        factions.PlayerKilledByUnknown = unknown;
        long identity = victim.GetPlayerIdentityId();
        if (
            !damaged
            || victim.StatComp?.Health is not { } health
            || health.Value - health.MinValue >= 0.001f
            || MySession.Static.Players.TryGetIdentity(identity) == null
        )
            return;
        bool npc = victim.GetPlayerId(out MyPlayer.PlayerId id) && id.SerialId != 0;
        // The game takes no reputation for an NPC that kills an NPC.
        if (
            !npc
            || MySession.Static.Players.TryGetPlayerId(m_blastPlayer, out MyPlayer.PlayerId killer)
                && killer.SerialId == 0
        )
            factions.DamageFactionPlayerReputation(
                m_blastPlayer,
                identity,
                npc ? MyReputationDamageType.KillingNpc : MyReputationDamageType.Killing
            );
        factions.PlayerKilledByPlayer?.Invoke(identity, m_blastPlayer);
        Interlocked.Increment(ref m_bodyCredits);
    }

    /// <summary>Game thread (MyMissile.HitEntity prefix, server): true when this did the hit in place of the game. A
    /// missile takes what its health pool allows from the body it hits and explodes when the body lives on. A
    /// ghost never dies here, so the missile would explode at every ghost. When its pool covers the health the ghost
    /// shows, or the ghost shows a dead body, it goes on as the game has it do after a kill. The contact damage goes
    /// to the ghost's DoDamage, which the hit relay takes to the body.</summary>
    internal static bool MissilePasses(MyMissile missile)
    {
        if (
            !missile.m_collisionPoint.HasValue
            || missile.m_collidedEntity is not MyCharacter body
            || !GhostCharacters.TryGhost(body, out GhostCharacters.GhostInfo ghost)
        )
            return false;
        // Until the feed says that the body died, the missile may still touch the ghost it went through.
        bool dead =
            m_passed == (missile.EntityId, ghost.Entity)
            || GhostCharacters.TryLast(ghost.Entity, out GhostCharacters.Sample last)
                && last.Is(GhostCharacters.SampleFlags.Dead);
        float health = dead ? 0 : body.StatComp?.Health?.Value ?? 0;
        if (body.CharacterGeneralDamageModifier > 0)
            health /= body.CharacterGeneralDamageModifier;
        if (missile.m_healthPool < health)
            return false;
        if (health > 0)
            body.DoDamage(
                health,
                MyDamageType.Rocket,
                updateSync: true,
                0,
                missile.m_missileAmmoDefinition.Id.SubtypeId
            );
        missile.m_healthPool -= health;
        missile.m_collidedEntity.Unpin();
        missile.m_collidedEntity = null;
        m_passed = (missile.EntityId, ghost.Entity);
        if (!dead)
            Interlocked.Increment(ref m_ghostsPassed);
        return true;
    }
}
