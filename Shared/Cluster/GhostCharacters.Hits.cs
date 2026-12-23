using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Utils;
using VRageMath;
using Rules = ClusterPlugin.GhostCharacterHitRules;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: damage to a ghost character. Every damage to a character ends in <c>MyCharacter.DoDamage</c>; for a
/// ghost the call is taken off it (<see cref="RelayDamage"/>) and, when its cause is on this node, sent to the node
/// that simulates the body: the calls of one cause on one victim are summed and travel in the weapons batch
/// (<c>POST /cluster/ghost-weapons</c>, GhostGrids.Weapons.cs), never as a request of their own. That node checks
/// the record (<see cref="Admit"/>) and applies it through the game's own <c>DoDamage</c>, so health, death, the loot
/// bag and the damage handlers of mods run there as for any other damage. The attacker's player is not on that
/// node, so the two things the game does by the attacker's player are done by its identity: the faction's friendly
/// fire switch and the credit for a kill.
///
/// <c>ghostCharacter.hitRelay=false</c>: a ghost still takes no damage and nothing is sent or applied.
/// </summary>
internal static partial class GhostCharacters
{
    private const string NotHere = "not simulated here";

    /// <summary>One cause's damage to one character, as the showing node sends it.</summary>
    internal sealed class HitMessage
    {
        /// <summary>The victim's entity id on the node that simulates it.</summary>
        public long Victim { get; set; }
        public string Type { get; set; }

        /// <summary>The sum of <see cref="Count"/> calls, as given to DoDamage (before the victim's modifiers).</summary>
        public float Damage { get; set; }
        public int Count { get; set; }

        /// <summary>The attacker on the sender: the character for a hand weapon or tool, else the entity DoDamage
        /// was given (a block, a grid, a bot); 0 when the game named none.</summary>
        public long Attacker { get; set; }

        /// <summary>The attacker's grid, 0 when it is none or has none.</summary>
        public long Grid { get; set; }

        /// <summary>The identity of the player the game would take for the attacker on one node (a controlled
        /// character, with a hand weapon or not), 0 when it would take none (a turret, a ship's gun, a ram).</summary>
        public long Player { get; set; }

        /// <summary>The ammunition's subtype, or empty.</summary>
        public string Ammo { get; set; }

        /// <summary>The point of the attacker's box nearest to the victim, null when the attacker is unknown.</summary>
        public double[] From { get; set; }

        /// <summary>Where the sender showed the victim at <see cref="WallTicks"/> (the sender's wall time).</summary>
        public double[] Shown { get; set; }
        public long WallTicks { get; set; }

        /// <summary>Sent a second time, to the node the victim hopped to.</summary>
        public bool Retried { get; set; }
    }

    /// <summary>What the simulating node says of a record that was refused or that killed; the others it applied
    /// and says nothing of.</summary>
    internal sealed class HitResult
    {
        public long Victim { get; set; }
        public long Attacker { get; set; }
        public string Type { get; set; }
        public string Refused { get; set; }
        public bool Killed { get; set; }
    }

    private sealed record Outgoing(string Node, HitMessage Message);

    // ------------------------------------------------------------------ sender state

    /// <summary>Any thread, under its own lock: (victim, attacker, type, ammunition) -> what waits for a batch.</summary>
    private static readonly Rules.Sums<(long, long, string, string), Outgoing> Pending = new();
    private static int m_pending;

    /// <summary>Under the lock of <see cref="Pending"/>: (victim, attacker) -> the contact between them.</summary>
    private static readonly Rules.Contacts<(long, long)> Rams = new(quietMs: 1000);

    // ------------------------------------------------------------------ receiver state (game thread)

    private static readonly Rules.Rate BySender = new();
    private static readonly Rules.Rate ByVictim = new();
    private static long m_rateTrimMs;

    /// <summary>The largest multipliers of any weapon: the record names the ammunition, not the weapon.</summary>
    private static float m_damageMultiplier,
        m_rangeMultiplier;

    // ------------------------------------------------------------------ counters (any thread)

    private static long m_hitCalls,
        m_hitsSwallowed,
        m_blastsSwallowed,
        m_hitsSent,
        m_hitRecordsSent,
        m_hitsAggregated,
        m_hitsRetried,
        m_hitsUndelivered,
        m_killsCredited,
        m_hitsReceived,
        m_hitRecordsReceived,
        m_hitsApplied,
        m_hitsDeclined,
        m_hitsFriendly,
        m_hitsUnverified,
        m_kills;
    private static long m_refusalLogMs;
    private static readonly ConcurrentDictionary<string, long> HitsNotRelayed = new();
    private static readonly ConcurrentDictionary<string, long> HitsRefused = new();
    private static readonly ConcurrentDictionary<string, long> HitsRefusedBack = new();
    private static readonly List<object> RecentHits = new();

    private static bool HitRelay => Enabled && ClusterConfig.GetBool("ghostCharacter.hitRelay");

    /// <summary>Any thread. True while a record waits for a batch: the weapons tick must run.</summary>
    internal static bool HitsPending => Volatile.Read(ref m_pending) != 0;

    // ================================================================== showing node

    /// <summary>
    /// MyCharacter.DoDamage prefix, for a ghost: the call is never applied here. It is relayed when its cause is on
    /// this node. A blast is not: the explosion relay brings the explosion to the victim's node, which damages its
    /// own characters, so a relayed blast damage would count twice.
    /// </summary>
    internal static void RelayDamage(
        MyCharacter ghost,
        float damage,
        MyStringHash damageType,
        bool sync,
        long attackerId,
        MyStringHash? extraInfo
    )
    {
        Interlocked.Increment(ref m_hitCalls);
        string type = damageType.String ?? "";
        if (type == Rules.Explosion)
        {
            Interlocked.Increment(ref m_blastsSwallowed);
            return;
        }
        if (!HitRelay || !TryGhost(ghost, out GhostInfo info))
        {
            Interlocked.Increment(ref m_hitsSwallowed);
            return;
        }
        // Zero is what the game passes for a shot it decided not to count (a friendly rifle shot, a tool on an ally).
        if (!(damage > 0) || float.IsInfinity(damage))
        {
            NotRelayed("no damage");
            return;
        }
        if (!Rules.Relayed(type))
        {
            NotRelayed(type);
            return;
        }
        MyEntities.TryGetEntityById(attackerId, out MyEntity attacker);
        MyEntity root = attacker?.GetTopMostParent() ?? attacker;
        // A ghost does nothing here: what it pictures acts on its own node.
        if (attacker != null && (IsGhost(attacker) || GhostGrids.IsGhost(attacker)))
        {
            NotRelayed("attacker is a ghost");
            return;
        }
        if (type == Rules.Environment)
        {
            // A contact. The victim's node has the voxels and the victim's own speed; what it lacks is a body of
            // this node that moves into the victim.
            if (attacker == null || attacker is MyVoxelBase)
            {
                NotRelayed("contact with the surroundings");
                return;
            }
            if ((root.Physics?.LinearVelocity.Length() ?? 0) < Rules.RamSpeed)
            {
                NotRelayed("contact with a body at rest");
                return;
            }
        }
        // The game's own rule for the player behind an attacker (MyCharacter.DoDamage).
        MyCharacter wielder =
            attacker as MyCharacter
            ?? (attacker as IMyGunBaseUser)?.Owner as MyCharacter
            ?? (attacker as MyHandDrill)?.Owner;
        MyEntity body = wielder ?? attacker;
        Vector3D shown = ghost.PositionComp.GetPosition();
        string ammo = extraInfo?.String ?? "";
        long attackerSent = body?.EntityId ?? attackerId;
        long now = Environment.TickCount64;
        long wall = DateTime.UtcNow.Ticks;
        double[] from = null;
        if (body != null)
        {
            BoundingBoxD box = body.PositionComp.WorldAABB;
            from = Raw(Vector3D.Clamp(shown, box.Min, box.Max));
        }
        long hold = Rules.IsSteady(type)
            ? Math.Max(1, ClusterConfig.GetInt("ghostCharacter.feedFrames")) * 16L
            : 0;
        bool ram = type == Rules.Environment;
        bool first;
        lock (Pending)
        {
            if (ram && !Rams.Counts((info.Character, attackerSent), now, hold))
            {
                NotRelayed("the same contact");
                return;
            }
            first = Pending.Add(
                (info.Character, attackerSent, type, ammo),
                now,
                hold,
                () =>
                    new Outgoing(
                        info.Node,
                        new HitMessage
                        {
                            Victim = info.Character,
                            Type = type,
                            Damage = damage,
                            Count = 1,
                            Attacker = attackerSent,
                            Grid = (root as MyCubeGrid)?.EntityId ?? 0,
                            Player =
                                MyPlayer.GetPlayerFromCharacter(wielder)?.Identity?.IdentityId ?? 0,
                            Ammo = ammo,
                            From = from,
                            Shown = Raw(shown),
                            WallTicks = wall,
                        }
                    ),
                waiting =>
                {
                    HitMessage message = waiting.Message;
                    if (ram)
                    {
                        // The strongest call, never more than the same ram does on one node.
                        message.Damage = Math.Max(message.Damage, damage);
                        return;
                    }
                    message.Damage += damage;
                    message.Count++;
                    message.From = from;
                    message.Shown = Raw(shown);
                    message.WallTicks = wall;
                }
            );
            Volatile.Write(ref m_pending, Pending.Count);
        }
        if (!first)
            Interlocked.Increment(ref m_hitsAggregated);
        // The victim flinches for the shooter's clients as it does on one node, once per record.
        else if (sync)
            ghost.TriggerCharacterAnimationEvent("hurt", sync: true);
    }

    private static void NotRelayed(string why)
    {
        Interlocked.Increment(ref m_hitsSwallowed);
        HitsNotRelayed.AddOrUpdate(why, 1, (_, count) => count + 1);
    }

    /// <summary>Game thread (the weapons tick, before it posts): the records that are due, each to its node.</summary>
    internal static void DrainHits(Action<string, HitMessage> send)
    {
        if (!HitsPending)
            return;
        List<Outgoing> due;
        lock (Pending)
        {
            due = Pending.Due(Environment.TickCount64);
            Volatile.Write(ref m_pending, Pending.Count);
        }
        foreach (Outgoing record in due)
        {
            send(record.Node, record.Message);
            Interlocked.Increment(ref m_hitRecordsSent);
            Interlocked.Add(ref m_hitsSent, record.Message.Count);
        }
    }

    /// <summary>Pool thread: the answer to a batch that carried records, or null when it was not delivered.</summary>
    internal static void HitsAnswered(string node, HitMessage[] sent, HitResult[] results)
    {
        if (results == null)
        {
            Interlocked.Add(ref m_hitsUndelivered, sent.Sum(hit => (long)hit.Count));
            return;
        }
        foreach (HitResult result in results)
        {
            HitMessage hit = sent.FirstOrDefault(m =>
                m.Victim == result.Victim && m.Attacker == result.Attacker && m.Type == result.Type
            );
            if (hit == null)
                continue;
            if (result.Killed)
            {
                Interlocked.Increment(ref m_killsCredited);
                Log(
                    "character "
                        + hit.Victim
                        + " of "
                        + node
                        + " was killed by "
                        + (hit.Player != 0 ? "player " + hit.Player : "entity " + hit.Attacker)
                        + " ("
                        + hit.Type
                        + ")"
                );
                if (hit.Player != 0)
                    ClusterControlServer.Invoke(() => ShowKill(hit.Player));
            }
            if (result.Refused == null)
                continue;
            // The body hopped: once more, to the node the ghost is fed from now.
            if (
                result.Refused == NotHere
                && !hit.Retried
                && TryGhostOf(hit.Victim, out GhostInfo info)
                && info.Node != node
            )
            {
                hit.Retried = true;
                lock (Pending)
                {
                    Pending.Add(
                        (hit.Victim, hit.Attacker, hit.Type + "/again", hit.Ammo ?? ""),
                        Environment.TickCount64,
                        0,
                        () => new Outgoing(info.Node, hit),
                        _ => { }
                    );
                    Volatile.Write(ref m_pending, Pending.Count);
                }
                Interlocked.Increment(ref m_hitsRetried);
                continue;
            }
            HitsRefusedBack.AddOrUpdate(result.Refused, 1, (_, count) => count + 1);
        }
    }

    /// <summary>Game thread: the kill marker on the attacker's HUD, which the game shows when the hit character's
    /// health is gone after the shot. A ghost's health never changes, so the victim's node has to say it.</summary>
    private static bool ShowKill(long identity)
    {
        if (!MySession.Static.Players.TryGetPlayerId(identity, out MyPlayer.PlayerId player))
            return false;
        MySession.HitIndicatorActivation(MySession.MyHitIndicatorTarget.Kill, player.SteamId);
        return true;
    }

    // ================================================================== simulating node

    /// <summary>Game thread (a weapons batch is applied): the records of one batch, each checked and applied.
    /// Returns what the sender has to know: the refused ones and the kills.</summary>
    internal static HitResult[] ApplyHits(string source, HitMessage[] hits)
    {
        List<HitResult> results = new();
        long now = Environment.TickCount64;
        if (now - m_rateTrimMs > 10_000)
        {
            m_rateTrimMs = now;
            BySender.Trim(now);
            ByVictim.Trim(now);
        }
        foreach (HitMessage hit in hits)
        {
            Interlocked.Increment(ref m_hitRecordsReceived);
            Interlocked.Add(ref m_hitsReceived, Math.Max(1, hit.Count));
            bool killed = false;
            string refused;
            try
            {
                refused = Admit(source, hit, now, out MyCharacter victim, out long attacker);
                if (refused == null)
                    killed = Hurt(victim, hit, attacker);
            }
            catch (Exception exception)
            {
                refused = "failed here: " + exception.Message;
            }
            if (refused != null)
            {
                HitsRefused.AddOrUpdate(refused, 1, (_, count) => count + 1);
                if (now - m_refusalLogMs > 10_000)
                {
                    m_refusalLogMs = now;
                    Log(
                        "hit on character "
                            + hit.Victim
                            + " from "
                            + source
                            + " refused: "
                            + refused
                            + " (refusals so far: "
                            + string.Join(
                                ", ",
                                HitsRefused.Select(pair => pair.Key + " " + pair.Value)
                            )
                            + ")"
                    );
                }
            }
            Remember(
                new
                {
                    victim = hit.Victim,
                    from = source,
                    type = hit.Type,
                    damage = hit.Damage,
                    count = hit.Count,
                    attacker = hit.Attacker,
                    player = hit.Player,
                    ammo = hit.Ammo,
                    refused,
                    killed,
                }
            );
            if (refused != null || killed)
                results.Add(
                    new HitResult
                    {
                        Victim = hit.Victim,
                        Attacker = hit.Attacker,
                        Type = hit.Type,
                        Refused = refused,
                        Killed = killed,
                    }
                );
        }
        return results.ToArray();
    }

    /// <summary>
    /// Why a record is not applied, null when it is. In this order: the relay is on; the record is whole and of a
    /// relayed type; the rate caps of the sender and of the victim; the victim is a living body on foot that this
    /// node simulates; the attacker is on the sending node as far as this node knows; the damage is at most what
    /// the weapon does per hit, the attacker within its reach and the victim shown within
    /// <c>ghostCharacter.hitToleranceCm</c> of where it was (<see cref="Rules.Refusal"/>).
    /// </summary>
    private static string Admit(
        string source,
        HitMessage hit,
        long now,
        out MyCharacter victim,
        out long attacker
    )
    {
        victim = null;
        attacker = 0;
        if (!HitRelay)
            return "ghostCharacter.hitRelay is off";
        if (hit.Shown is not { Length: 3 } || hit.From is not (null or { Length: 3 }))
            return "malformed";
        string type = hit.Type ?? "";
        if (!Rules.Relayed(type))
            return "type not relayed";
        int cap = ClusterConfig.GetInt("ghostCharacter.maxHitsPerSecond");
        int count = Math.Max(1, hit.Count);
        if (
            !BySender.Take(source, count, now, cap)
            || !ByVictim.Take(hit.Victim.ToString(), count, now, cap)
        )
            return "rate";
        if (
            MyEntities.GetEntityById(hit.Victim) is not MyCharacter { MarkedForClose: false } body
            || IsGhost(body)
        )
            return NotHere;
        if (body.IsDead)
            return "dead";
        if (body.Parent != null || body.IsSitting)
            return "seated";
        victim = body;

        // Where the attacker is, as far as this node knows: its player's node by the cluster's list, the source of its
        // ghost or of its grid's ghost here, or here. Each of them lags behind a hop by up to a few seconds, so the
        // sender is believed when any one names it.
        List<string> places = new();
        if (hit.Player != 0)
            places.Add(
                OnlinePlayersService
                    .Cluster.FirstOrDefault(player => player.IdentityId == hit.Player)
                    ?.Node
            );
        if (TryGhostOf(hit.Attacker, out GhostInfo ghost))
        {
            places.Add(ghost.Node);
            attacker = ghost.Entity;
        }
        places.Add(GhostGrids.NodeOfGrid(hit.Grid));
        if (attacker == 0 && MyEntities.GetEntityById(hit.Attacker) is { } local)
        {
            attacker = hit.Attacker;
            // A ghost grid's block keeps its id (its grid is in the list); anything else with that id is simulated here.
            if (hit.Grid == 0 && !GhostGrids.IsGhost(local))
                places.Add(NodeId);
        }
        places.RemoveAll(string.IsNullOrEmpty);
        if (places.Count == 0)
            Interlocked.Increment(ref m_hitsUnverified);
        else if (!places.Contains(source))
            return "attacker not on the sender";

        Vector3D shown = new(hit.Shown[0], hit.Shown[1], hit.Shown[2]);
        Vector3D truth = body.PositionComp.GetPosition();
        double tolerance = ClusterConfig.GetInt("ghostCharacter.hitToleranceCm") / 100.0;
        long wall = ToLocalTicks(source, hit.WallTicks);
        if (TryPoseAt(hit.Victim, wall, out Pose pose))
            truth = pose.Position;
        else if (tolerance > 0)
        {
            // Newer than the last record kept: the body moved on for that long since.
            double age = Math.Clamp(
                (DateTime.UtcNow.Ticks - wall) / (double)TimeSpan.TicksPerSecond,
                0,
                PoseSeconds
            );
            tolerance += (body.Physics?.LinearVelocity.Length() ?? 0) * age;
        }
        float perHit = Rules.ToolCap(type);
        double trajectory = 0,
            speed = 0;
        if (type is "Bullet" or "Bolt")
        {
            if (
                MyDefinitionManager.Static.GetAmmoDefinition(
                    new MyDefinitionId(typeof(MyObjectBuilder_AmmoDefinition), hit.Ammo ?? "")
                )
                is not MyProjectileAmmoDefinition ammo
            )
                return "unknown ammunition";
            if (m_damageMultiplier == 0)
            {
                var weapons = MyDefinitionManager
                    .Static
                    .m_definitions
                    .m_weaponDefinitionsById
                    .Values;
                m_rangeMultiplier = weapons
                    .Select(weapon => weapon.RangeMultiplier)
                    .Append(1)
                    .Max();
                m_damageMultiplier = weapons
                    .Select(weapon => weapon.DamageMultiplier)
                    .Append(1)
                    .Max();
            }
            perHit =
                Math.Max(ammo.ProjectileHealthDamage, ammo.ProjectileHeadShotDamage)
                * m_damageMultiplier;
            trajectory = ammo.MaxTrajectory * m_rangeMultiplier;
            speed = ammo.DesiredSpeed;
        }
        return Rules.Refusal(
            hit.Damage,
            hit.Count,
            perHit,
            hit.From == null ? null : new Vector3D(hit.From[0], hit.From[1], hit.From[2]),
            shown,
            truth,
            Rules.Reach(type, trajectory, speed, MyGridPhysics.ShipMaxLinearVelocity()),
            tolerance
        );
    }

    /// <summary>
    /// Game thread: the damage, through the game's own DoDamage. True when it killed. The game finds no player for
    /// an attacker of another node, so it would skip the faction's friendly fire switch and book every kill as one
    /// by nobody; both are done here by the attacker's identity, as the game does them by its player.
    /// </summary>
    private static bool Hurt(MyCharacter victim, HitMessage hit, long attacker)
    {
        long victimIdentity =
            MyPlayer.GetPlayerFromCharacter(victim)?.Identity?.IdentityId
            ?? victim.GetPlayerIdentityId();
        MyFactionCollection factions = MySession.Static.Factions;
        bool byPlayer = hit.Player != 0 && hit.Player != victimIdentity;
        if (
            byPlayer
            && factions.TryGetPlayerFaction(victimIdentity)
                is MyFaction { EnableFriendlyFire: false } own
            && own.IsMember(hit.Player)
        )
        {
            Interlocked.Increment(ref m_hitsFriendly);
            return false;
        }
        MyStringHash? extra = string.IsNullOrEmpty(hit.Ammo)
            ? null
            : MyStringHash.GetOrCompute(hit.Ammo);
        // The game's "killed by nobody" is held back while a known player's hit is applied.
        Action<long> byUnknown = factions.PlayerKilledByUnknown;
        if (byPlayer)
            factions.PlayerKilledByUnknown = null;
        bool applied;
        try
        {
            applied = victim.DoDamage(
                hit.Damage,
                MyStringHash.GetOrCompute(hit.Type),
                updateSync: true,
                attacker,
                extra
            );
        }
        finally
        {
            if (byPlayer)
                factions.PlayerKilledByUnknown = byUnknown + factions.PlayerKilledByUnknown;
        }
        if (!applied)
        {
            // A safe zone, an invulnerable admin, a mod's damage handler: the victim's node decides.
            Interlocked.Increment(ref m_hitsDeclined);
            return false;
        }
        Interlocked.Add(ref m_hitsApplied, Math.Max(1, hit.Count));
        if (victim.StatComp?.Health is not { } health || health.Value - health.MinValue >= 0.001f)
            return false;
        Interlocked.Increment(ref m_kills);
        Log(
            "character "
                + victim.EntityId
                + " (identity "
                + victimIdentity
                + ") was killed from another node by "
                + (hit.Player != 0 ? "player " + hit.Player : "entity " + hit.Attacker)
                + " ("
                + hit.Type
                + ")"
        );
        if (!byPlayer || victimIdentity == 0)
            return true;
        // As MyCharacter.DoDamage does for a killer it has a player for.
        bool npcVictim = victim.GetPlayerId(out MyPlayer.PlayerId id) && id.SerialId != 0;
        bool realKiller =
            !MySession.Static.Players.TryGetPlayerId(hit.Player, out MyPlayer.PlayerId killer)
            || killer.SerialId == 0;
        if (!npcVictim || realKiller)
            factions.DamageFactionPlayerReputation(
                hit.Player,
                victimIdentity,
                npcVictim ? MyReputationDamageType.KillingNpc : MyReputationDamageType.Killing
            );
        factions.PlayerKilledByPlayer?.Invoke(victimIdentity, hit.Player);
        return true;
    }

    private static void Remember(object entry)
    {
        lock (RecentHits)
        {
            if (RecentHits.Count >= 50)
                RecentHits.RemoveAt(0);
            RecentHits.Add(entry);
        }
    }

    // ================================================================== status

    /// <summary>Handler thread: GET /cluster/ghost-character-hits[?reset=true].</summary>
    internal static object HitStatus(bool reset)
    {
        object[] recent;
        lock (RecentHits)
        {
            recent = RecentHits.ToArray();
            if (reset)
                RecentHits.Clear();
        }
        var status = new
        {
            relay = HitRelay,
            // the showing node
            calls = Interlocked.Read(ref m_hitCalls),
            swallowed = Interlocked.Read(ref m_hitsSwallowed),
            notRelayed = HitsNotRelayed.ToDictionary(pair => pair.Key, pair => pair.Value),
            explosionsSwallowed = Interlocked.Read(ref m_blastsSwallowed),
            sent = Interlocked.Read(ref m_hitsSent),
            recordsSent = Interlocked.Read(ref m_hitRecordsSent),
            aggregated = Interlocked.Read(ref m_hitsAggregated),
            retried = Interlocked.Read(ref m_hitsRetried),
            undelivered = Interlocked.Read(ref m_hitsUndelivered),
            refusedByPeer = HitsRefusedBack.ToDictionary(pair => pair.Key, pair => pair.Value),
            killsCredited = Interlocked.Read(ref m_killsCredited),
            // the simulating node
            received = Interlocked.Read(ref m_hitsReceived),
            recordsReceived = Interlocked.Read(ref m_hitRecordsReceived),
            applied = Interlocked.Read(ref m_hitsApplied),
            declinedByGame = Interlocked.Read(ref m_hitsDeclined),
            friendlyFire = Interlocked.Read(ref m_hitsFriendly),
            unverifiedAttacker = Interlocked.Read(ref m_hitsUnverified),
            refused = HitsRefused.ToDictionary(pair => pair.Key, pair => pair.Value),
            kills = Interlocked.Read(ref m_kills),
            recent,
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_hitCalls, 0);
            Interlocked.Exchange(ref m_hitsSwallowed, 0);
            Interlocked.Exchange(ref m_blastsSwallowed, 0);
            Interlocked.Exchange(ref m_hitsSent, 0);
            Interlocked.Exchange(ref m_hitRecordsSent, 0);
            Interlocked.Exchange(ref m_hitsAggregated, 0);
            Interlocked.Exchange(ref m_hitsRetried, 0);
            Interlocked.Exchange(ref m_hitsUndelivered, 0);
            Interlocked.Exchange(ref m_killsCredited, 0);
            Interlocked.Exchange(ref m_hitsReceived, 0);
            Interlocked.Exchange(ref m_hitRecordsReceived, 0);
            Interlocked.Exchange(ref m_hitsApplied, 0);
            Interlocked.Exchange(ref m_hitsDeclined, 0);
            Interlocked.Exchange(ref m_hitsFriendly, 0);
            Interlocked.Exchange(ref m_hitsUnverified, 0);
            Interlocked.Exchange(ref m_kills, 0);
            HitsNotRelayed.Clear();
            HitsRefused.Clear();
            HitsRefusedBack.Clear();
        }
        return status;
    }
}

internal static partial class GhostGrids
{
    /// <summary>Game thread. The node that simulates a grid as far as this node knows: the source of its ghost
    /// here, this node for a grid simulated here, null for a grid this node does not have.</summary>
    internal static string NodeOfGrid(long grid) =>
        grid == 0 ? null
        : ByEntity.TryGetValue(grid, out Ghost ghost) ? ghost.Source
        : MyEntities.GetEntityById(grid) is MyCubeGrid { MarkedForClose: false } ? NodeId
        : null;
}
