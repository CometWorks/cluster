using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Physics;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Weapons;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: what weapons send between nodes, and explosions. Each frame a node posts one batch to each node it has
/// something for (<c>POST /cluster/ghost-weapons</c>): the missiles handed over (GhostGrids.Missiles.cs), the ends and
/// turns of missiles whose copies the other node's clients fly, the explosions the other node has to apply or
/// show, and the damage its ghosts have to show (GhostGrids.Damage.cs).
///
/// An explosion happens on one node (<see cref="ExplosionAdded"/>, the game's own sync point). That node damages
/// what it simulates; ghosts are indestructible. Every node with a ghost here within <c>explosion.relayMeters</c>
/// gets a copy and adds it as its own explosion: it damages the grids, characters and floating objects it simulates
/// and shows it to its clients. Each of those exists on one node, so nothing is damaged twice. Voxels are cut on the
/// first node only and travel by the voxel journal.
/// </summary>
internal static partial class GhostGrids
{
    private const int MaxExplosionsPerBatch = 500;
    private const double MaxExplosionRadius = 300;

    /// <summary>Batches on their way to one node. While that many wait for an answer (the node stands still), what
    /// comes after them collects in the outbox and leaves as one batch.</summary>
    private const int MaxBatchesInFlight = 64;

    /// <summary>Batches of one node that wait for the game thread here.</summary>
    private const int MaxBatchesWaiting = 256;

    /// <summary>Game thread: what waits for the next frame's batch, by node.</summary>
    private sealed class Outbox
    {
        public readonly List<MissileMessage> Missiles = new();
        public readonly List<ExplosionMessage> Explosions = new();
        public readonly List<CourseMessage> Courses = new();
        public readonly List<long> Ends = new();
        public readonly List<DamageMessage> Damage = new();

        /// <summary>SE-3032: damage to characters of that node (GhostCharacters.Hits.cs).</summary>
        public readonly List<GhostCharacters.HitMessage> CharacterHits = new();
    }

    private static readonly Dictionary<string, Outbox> Outgoing = new();

    /// <summary>Unique also after a restart, so a peer never takes a new batch for a repeated one.</summary>
    private static long m_batchSeq = DateTime.UtcNow.Ticks;

    /// <summary>Node -> the batches on their way to it.</summary>
    private static readonly ConcurrentDictionary<string, int> InFlight = new();

    /// <summary>The peers' batches until the next frame, and the answers: a repeated post gets the first answer and
    /// nothing is applied twice. Kept far longer than a sender repeats a batch.</summary>
    private static readonly WeaponInbox<WeaponBatch, WeaponAnswer> Inbox = new(
        MaxBatchesWaiting,
        keepMs: 6 * WeaponRelay.GiveUpMs
    );

    /// <summary>Explosion center -> the identity its damage counts for, when the game can't tell it from the owner
    /// entity: a crossed missile's blast and an explosion relayed here. Read by the blast's damage pass.</summary>
    private static readonly ConcurrentDictionary<
        Vector3D,
        (long Attacker, long Ms)
    > BlastAttackers = new();

    /// <summary>Game thread: explosion center -> what a ray that reaches the center of a relayed explosion starts
    /// with, when the sender had a block there (<see cref="CoreOf"/>).</summary>
    private static readonly Dictionary<
        Vector3D,
        (MyGridExplosion.MyRaycastDamageInfo Start, long Ms)
    > BlastCores = new();

    /// <summary>Game thread: the damage feed's messages that wait until the relayed explosions added before them
    /// did their damage: their rays have to find the ghosts' blocks as the sender's rays found the real ones. Each
    /// waits for those only, a second at most, however many explosions follow.</summary>
    private static readonly HeldUntil<(string Source, DamageMessage Message)> HeldDamage = new();

    /// <summary>Game thread: the ghosts the rays of the current explosion can meet.</summary>
    private static readonly NearBlast<Ghost> BlastGhosts = new();

    /// <summary>The frame after which every relayed explosion added so far has done its damage.</summary>
    private static long m_blastsDone;

    /// <summary>Game thread: a relayed explosion is being added, which is not relayed again.</summary>
    private static bool m_applyingRelayed;
    private static long m_explosionsSent;
    private static long m_explosionsLost;
    private static long m_explosionsApplied;
    private static long m_explosionsRefused;

    private static bool ExplosionRelay => ClusterConfig.GetBool("explosion.relay");

    /// <summary>explosion.ghostShield, read once a second: the blast's rays ask for it block by block.</summary>
    private static bool m_ghostShield = true;

    /// <summary>explosion.nearestGridFirst, read once a second.</summary>
    private static bool m_nearestGridFirst;

    /// <summary>Game thread: scratch list of <see cref="BlastOrder"/>.</summary>
    private static readonly List<MyCubeGrid> BlastGrids = new();

    // ================================================================== sender

    private static Outbox To(string node)
    {
        if (!Outgoing.TryGetValue(node, out Outbox box))
            Outgoing[node] = box = new Outbox();
        return box;
    }

    /// <summary>Game thread, every frame: posts what waits, one batch per node.</summary>
    private static void FlushWeapons()
    {
        if (m_frame % 60 == 0)
        {
            m_ghostShield = ClusterConfig.GetBool("explosion.ghostShield");
            m_nearestGridFirst = ClusterConfig.GetBool("explosion.nearestGridFirst");
        }
        if (BlastAttackers.Count > 0 && m_frame % 600 == 0)
            foreach ((Vector3D center, (long _, long ms)) in BlastAttackers)
                if (Environment.TickCount64 - ms > 10_000)
                    BlastAttackers.TryRemove(center, out _);
        if (BlastCores.Count > 0 && m_frame % 600 == 0)
            foreach (Vector3D center in BlastCores.Keys.ToArray())
                if (Environment.TickCount64 - BlastCores[center].Ms > 10_000)
                    BlastCores.Remove(center);
        ShowDueDamage();
        GhostCharacters.DrainHits((node, hit) => To(node).CharacterHits.Add(hit));
        if (Outgoing.Count == 0)
            return;
        foreach ((string node, Outbox box) in Outgoing.ToArray())
        {
            if (InFlight.GetValueOrDefault(node) >= MaxBatchesInFlight)
                continue;
            Outgoing.Remove(node);
            WeaponBatch batch = new WeaponBatch
            {
                Source = NodeId,
                Seq = Interlocked.Increment(ref m_batchSeq),
                Missiles = box.Missiles.ToArray(),
                Explosions = box.Explosions.ToArray(),
                Courses = box.Courses.ToArray(),
                Ends = box.Ends.ToArray(),
                Damage = box.Damage.ToArray(),
                CharacterHits = box.CharacterHits.ToArray(),
            };
            InFlight.AddOrUpdate(node, 1, (_, count) => count + 1);
            Task.Run(async () =>
            {
                try
                {
                    await PostBatch(node, batch);
                }
                catch (Exception exception)
                {
                    Log("weapon batch to " + node + " failed: " + exception);
                }
                finally
                {
                    InFlight.AddOrUpdate(node, 0, (_, count) => count - 1);
                }
            });
        }
    }

    /// <summary>Pool thread: posts the batch until its fate is known (<see cref="WeaponRelay.Send"/>). No thread waits
    /// for the answer.</summary>
    private static async Task PostBatch(string node, WeaponBatch batch)
    {
        string body = Body(node, batch);
        (WeaponAnswer answer, bool undelivered, string failure) = await WeaponRelay.Send(() =>
            PostOnce(node, body)
        );
        if (batch.Missiles.Length > 0)
            MissilesAnswered(node, batch.Missiles, answer, undelivered, failure);
        if (batch.CharacterHits.Length > 0)
            GhostCharacters.HitsAnswered(
                node,
                batch.CharacterHits,
                answer == null
                    ? null
                    : answer.CharacterHits ?? Array.Empty<GhostCharacters.HitResult>()
            );
        if (answer != null)
            return;
        DamageUndelivered(batch.Damage);
        // An explosion can't be repeated later: the clients drop their copies of a missile at the end of its range, and
        // the other node's grids miss this blast.
        Interlocked.Add(ref m_explosionsLost, batch.Explosions.Length);
        if (batch.Explosions.Length + batch.Ends.Length + batch.Courses.Length > 0)
            Log(
                "weapon batch not delivered to "
                    + node
                    + " ("
                    + batch.Explosions.Length
                    + " explosion(s), "
                    + batch.Ends.Length
                    + " missile end(s)): "
                    + failure
            );
    }

    private static async Task<WeaponAnswer> PostOnce(string node, string body)
    {
        UnitFaults.LinkDelay();
        string control;
        try
        {
            control = SpawnDirectorService.ResolveNodeControl(node).Control;
        }
        catch (Exception exception)
        {
            // Nothing was sent.
            throw new HttpRequestException(
                HttpRequestError.NameResolutionError,
                exception.Message,
                exception
            );
        }
        using HttpResponseMessage response = await Http.PostAsync(
            control.TrimEnd('/') + "/cluster/ghost-weapons",
            new StringContent(body, Encoding.UTF8, "application/json")
        );
        response.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<WeaponAnswer>(await response.Content.ReadAsStringAsync());
    }

    /// <summary>The batch as JSON. A part with a number JSON has no form for (NaN, infinity) is left out; the rest
    /// goes.</summary>
    private static string Body(string node, WeaponBatch batch)
    {
        try
        {
            return JsonSerializer.Serialize(batch);
        }
        catch (ArgumentException exception)
        {
            int before = Parts(batch);
            batch.Missiles = WeaponRelay.Sendable(batch.Missiles);
            batch.Explosions = WeaponRelay.Sendable(batch.Explosions);
            batch.Courses = WeaponRelay.Sendable(batch.Courses);
            batch.Damage = WeaponRelay.Sendable(batch.Damage);
            batch.CharacterHits = WeaponRelay.Sendable(batch.CharacterHits);
            Log(
                (before - Parts(batch))
                    + " part(s) of a weapon batch to "
                    + node
                    + " left out: "
                    + exception.Message
            );
            return JsonSerializer.Serialize(batch);
        }
    }

    private static int Parts(WeaponBatch batch) =>
        batch.Missiles.Length
        + batch.Explosions.Length
        + batch.Courses.Length
        + batch.Damage.Length
        + batch.CharacterHits.Length;

    /// <summary>Where a grid is on this node, for the receiver to place things relative to it: a ghost as shown, a
    /// simulated grid as it is.</summary>
    private static Anchor AnchorOf(MyCubeGrid grid)
    {
        long now = DateTime.UtcNow.Ticks;
        if (!ByEntity.TryGetValue(grid.EntityId, out Ghost ghost))
            return new Anchor
            {
                Grid = grid.EntityId,
                Pose = Mat(grid.WorldMatrix),
                WallTicks = now,
            };
        bool moving = ghost.Motion is { Moving: true };
        return new Anchor
        {
            Grid = ghost.SourceGrid,
            Pose = Mat(moving ? ghost.Motion.Predict(out _, out _) : grid.WorldMatrix),
            WallTicks = moving || ghost.PlacedTicks == 0 ? now : ghost.PlacedTicks,
        };
    }

    /// <summary>Game thread (MyExplosions.AddExplosion postfix, server): an explosion was added here. The nodes
    /// that simulate something near it get a copy, and so do the nodes whose clients fly the missile that made it.</summary>
    internal static void ExplosionAdded(ref MyExplosionInfo info)
    {
        Flight exploding = m_exploding;
        if (
            m_applyingRelayed
            || !ExplosionRelay
            || (!Any && !GhostCharacters.Any && exploding == null)
        )
            return;
        Vector3D center = info.ExplosionSphere.Center;
        // The game looks for what to damage and push within twice the radius.
        double reach = info.ExplosionSphere.Radius * 2;
        double range = ClusterConfig.GetInt("explosion.relayMeters");
        // Node -> its nearest ghost inside the blast, null when its ghosts are only in sight of it.
        Dictionary<string, (Ghost Ghost, double Gap)> targets = new();
        foreach (Ghost ghost in ByEntity.Values)
        {
            if (ghost.Entity is not { MarkedForClose: false } entity)
                continue;
            double gap = entity.PositionComp.WorldAABB.Distance(center);
            if (gap > range)
                continue;
            bool known = targets.TryGetValue(ghost.Source, out (Ghost Ghost, double Gap) best);
            if (gap <= reach && (!known || best.Ghost == null || gap < best.Gap))
                targets[ghost.Source] = (ghost, gap);
            else if (!known)
                targets[ghost.Source] = (null, gap);
        }
        // SE-3032: a character on foot has no grid that stands for its node.
        BodyNodes(center, range, targets);
        foreach (string node in exploding?.Shown ?? Array.Empty<string>())
            targets.TryAdd(node, (null, 0));
        if (targets.Count == 0)
            return;
        long attacker = MySlimBlock.GetAttackerIdentityId(info.OwnerEntity);
        if (attacker == 0 && BlastAttackers.TryGetValue(center, out (long Attacker, long Ms) told))
            attacker = told.Attacker;
        MyCubeGrid hit = info.HitEntity?.GetTopMostParent() as MyCubeGrid;
        foreach ((string node, (Ghost ghost, double _)) in targets)
        {
            MyCubeGrid anchor = ghost?.Entity ?? hit;
            To(node)
                .Explosions.Add(
                    new ExplosionMessage
                    {
                        Center = Raw(center),
                        Radius = info.ExplosionSphere.Radius,
                        Damage = info.Damage,
                        PlayerDamage = info.PlayerDamage,
                        Impulse = info.StrengthImpulse,
                        Type = (int)info.ExplosionType,
                        Flags = (int)info.ExplosionFlags,
                        LifespanMs = info.LifespanMiliseconds,
                        RemoveDelayMs = info.ObjectsRemoveDelayInMiliseconds,
                        ParticleScale = info.ParticleScale,
                        VoxelCutoutScale = info.VoxelCutoutScale,
                        Direction =
                            info.Direction is { } direction && direction.IsValid()
                                ? Raw(direction)
                                : null,
                        Normal =
                            info.DirectionNormal is { } normal && normal.IsValid()
                                ? Raw(normal)
                                : null,
                        VoxelCenter = Raw(info.VoxelExplosionCenter),
                        PlaySound = info.PlaySound,
                        CheckIntersections = info.CheckIntersections,
                        Velocity = Raw(info.Velocity),
                        Origin = info.OriginEntity,
                        Effect = info.CustomEffect,
                        Sound = info.CustomSound?.GetCueName(),
                        KeepAffectedBlocks = info.KeepAffectedBlocks,
                        IgnoreFriendlyFire = info.IgnoreFriendlyFireSetting,
                        HitAngle = (int)info.EffectHitAngle,
                        DetonateAmmo = info.ShouldDetonateAmmo,
                        Owner = info.OwnerEntity?.EntityId ?? 0,
                        Hit = HitId(info.HitEntity),
                        Excluded = info.ExcludedEntity?.EntityId ?? 0,
                        Attacker = attacker,
                        Player = Credited(info.OwnerEntity, center),
                        Core = CoreOf(ref info),
                        Anchor = anchor is { MarkedForClose: false } ? AnchorOf(anchor) : null,
                    }
                );
            Interlocked.Increment(ref m_explosionsSent);
        }
    }

    /// <summary>What a ray that reaches the center starts with on this node, as [damage, distance]; null when the
    /// center is in the open. A warhead explodes while it is still in its grid: the game's ray from another grid ends
    /// in the warhead's block, and from there (MyGridExplosion.CastDDA) the damage falls off from the center of
    /// that cell. In the open it falls off only from where the ray left the damaged grid, which is far more damage
    /// (a wall 15 m from a large warhead lost 39 blocks next to the warhead and 72 without it). A node that has no
    /// body at the center, or no ghost of the warhead any more, needs to be told. Other exploding blocks (a gas
    /// tank, ammunition) are out of their grid by the time their explosion does its damage.</summary>
    private static float[] CoreOf(ref MyExplosionInfo info)
    {
        if (info.HitEntity is not MyWarhead { MarkedForClose: false, CubeGrid: { } grid })
            return null;
        // Warheads next to each other explode as one, around the middle of them.
        Vector3D center = info.ExplosionSphere.Center;
        Vector3I cell = grid.WorldToGridInteger(center);
        if (grid.GetCubeBlock(cell)?.FatBlock is not MyWarhead)
            return null;
        Vector3D cellCenter = Vector3D.Transform(cell * grid.GridSize, grid.WorldMatrix);
        return new[] { info.Damage, (float)(cellCenter - center).Length() };
    }

    /// <summary>The damage pass of an explosion (MyExplosion.ApplyVolumetricDamageToGrid prefix): the identity told
    /// for an explosion at this center, 0 when none.</summary>
    internal static long BlastAttacker(Vector3D center) =>
        BlastAttackers.TryGetValue(center, out (long Attacker, long Ms) told) ? told.Attacker : 0;

    /// <summary>Game thread (MyExplosion.ApplyVolumetricExplosion prefix), with explosion.nearestGridFirst on (off by
    /// default: it changes the stock game's results): the grids an explosion found in its sphere, put in a fixed order,
    /// nearest first. The game computes a block's damage along the first chain of blocks that reaches it, and it takes
    /// the grids in the order its pruning tree returns them. That order differs between two nodes, and between two runs
    /// on one. A grid that comes before the wall in front of it walks that wall from behind, in long chains that pass
    /// more armor on the way, and the wall loses fewer blocks than when its own blocks come first: 44 against 73 for a
    /// plate behind a wall of four layers, 8 m from a large warhead. With the nearest grid first every node computes a
    /// grid before what stands behind it, whether it simulates that or shows it as a ghost. Inside a grid the game's
    /// order stays, and so do the places of everything else in the list.</summary>
    internal static void BlastOrder(Vector3D center, List<MyEntity> entities)
    {
        if (!m_nearestGridFirst || entities == null)
            return;
        BlastGrids.Clear();
        foreach (MyEntity entity in entities)
            if (entity is MyCubeGrid grid)
                BlastGrids.Add(grid);
        if (BlastGrids.Count > 1)
        {
            BlastGrids.Sort((a, b) => BlastRank(a, center).CompareTo(BlastRank(b, center)));
            int next = 0;
            for (int index = 0; index < entities.Count; index++)
                if (entities[index] is MyCubeGrid)
                    entities[index] = BlastGrids[next++];
        }
        BlastGrids.Clear();
    }

    /// <summary>How near the grid's box is to the center, then how near the middle of that box (for two boxes
    /// around the center), then its id.</summary>
    private static (double, double, long) BlastRank(MyCubeGrid grid, Vector3D center)
    {
        BoundingBoxD box = grid.PositionComp.WorldAABB;
        return (box.Distance(center), Vector3D.DistanceSquared(box.Center, center), grid.EntityId);
    }

    /// <summary>Game thread (MyGridExplosion.CastPhysicsRay prefix): the ray from a block towards the blast, where it
    /// leaves the block's grid. The game asks Havok what is in between: another grid takes its share of the damage
    /// block by block. A ghost has no body there, so without this what stands behind another node's hull takes
    /// the open blast. When a ghost's block is the first thing on the ray, the walk goes on through the ghost as it
    /// would through the grid it pictures. A ray with nothing on it, of an explosion that had a block at its
    /// center on the sender's node, starts as it did there (<see cref="CoreOf"/>). False leaves the ray to the
    /// game.</summary>
    internal static bool BlastShield(
        MyGridExplosion explosion,
        Vector3D from,
        ref MyGridExplosion.MyRaycastDamageInfo result
    )
    {
        if (!m_ghostShield || (!Any && BlastCores.Count == 0))
            return false;
        Vector3D center = explosion.m_explosion.Center;
        LineD line = new LineD(from, center);
        MySlimBlock first = null;
        double nearest = double.MaxValue;
        List<Ghost> near = BlastGhosts.Of(
            center,
            // A meter for the rounding of the box test.
            Math.Max(explosion.m_explosion.Radius, line.Length) + 1,
            m_frame,
            () => ByEntity.Values,
            ghost =>
                ghost.Entity is { MarkedForClose: false } grid
                    ? grid.PositionComp.WorldAABB.Distance(center)
                    : double.MaxValue
        );
        foreach (Ghost ghost in near)
        {
            if (
                ghost.Entity is not { MarkedForClose: false } grid
                || !grid.PositionComp.WorldAABB.Intersects(ref line)
                || grid.RayCastBlocks(from, center) is not { } cell
                || grid.GetCubeBlock(cell) is not { } block
            )
                continue;
            double distance = Vector3D.DistanceSquared(from, grid.GridIntegerToWorld(cell));
            if (distance >= nearest)
                continue;
            nearest = distance;
            first = block;
        }
        if (first == null)
        {
            if (
                !BlastCores.TryGetValue(
                    center,
                    out (MyGridExplosion.MyRaycastDamageInfo Start, long Ms) core
                )
                || MyPhysics.CastRay(from, center, 29) != null
            )
                return false;
            result = core.Start;
            return true;
        }
        // Something with a body before the ghost: the game's ray takes that first and comes back here behind it.
        if (
            MyPhysics.CastRay(from, center, 29) is { } hit
            && Vector3D.DistanceSquared(from, hit.Position) < nearest
        )
            return false;
        // As the game does for a grid its ray hits.
        result = explosion.m_castBlocks.Contains(first)
            ? new MyGridExplosion.MyRaycastDamageInfo(0f, (float)line.Length)
            : explosion.CastDDA(first);
        return true;
    }

    // ================================================================== receiver

    /// <summary>Listener thread: POST /cluster/ghost-weapons from a peer. The batch waits for the next frame and the
    /// caller does not; null when the peer has too many waiting.</summary>
    internal static Task<WeaponAnswer> OnWeapons(string body)
    {
        WeaponBatch batch = JsonSerializer.Deserialize<WeaponBatch>(body);
        if (batch == null || string.IsNullOrEmpty(batch.Source) || batch.Source == NodeId)
            throw new ArgumentException("a weapon batch names the node that sent it");
        if (MySandboxGame.Static == null)
            return null;
        Task<WeaponAnswer> answer = Inbox.Put(batch.Source, batch.Seq, batch, out bool added);
        if (added)
            _ = ClusterControlServer.InvokeAsync(() =>
            {
                Inbox.ApplyNext(batch.Source, Take, Environment.TickCount64);
                return 0;
            });
        return answer;
    }

    /// <summary>Game thread.</summary>
    private static WeaponAnswer Take(WeaponBatch batch)
    {
        List<MissileRefusal> refused = new List<MissileRefusal>();
        List<MissileMessage> admitted = new List<MissileMessage>();
        foreach (MissileMessage message in batch.Missiles ?? Array.Empty<MissileMessage>())
        {
            message.Source = batch.Source;
            if (Admit(message) is { } reason)
                refused.Add(new MissileRefusal { Id = message.Id, Reason = reason });
            else
                admitted.Add(message);
        }
        int explosions = Apply(batch, admitted, refused);
        GhostCharacters.HitResult[] characterHits = batch.CharacterHits is { Length: > 0 } hits
            ? GhostCharacters.ApplyHits(batch.Source, hits)
            : null;
        foreach (MissileRefusal refusal in refused)
        {
            Interlocked.Increment(ref m_missilesTurnedAway);
            RememberMissile(
                new
                {
                    id = refusal.Id,
                    from = batch.Source,
                    refused = refusal.Reason,
                }
            );
        }
        return new WeaponAnswer
        {
            Refused = refused.ToArray(),
            Explosions = explosions,
            CharacterHits = characterHits,
        };
    }

    /// <summary>Game thread: the missiles first, so an explosion or an end in the same batch finds them.</summary>
    private static int Apply(
        WeaponBatch batch,
        List<MissileMessage> missiles,
        List<MissileRefusal> refused
    )
    {
        foreach (MissileMessage message in missiles)
        {
            string reason;
            try
            {
                reason = Arrive(message);
            }
            catch (Exception exception)
            {
                // Refused, so the sender puts it back.
                reason = "failed here: " + exception.Message;
            }
            if (reason != null)
                refused.Add(new MissileRefusal { Id = message.Id, Reason = reason });
        }
        // From here on nothing may fail the batch: its missiles fly here now, and a failed batch puts them back.
        foreach (CourseMessage course in batch.Courses ?? Array.Empty<CourseMessage>())
            try
            {
                Turn(course);
            }
            catch (Exception exception)
            {
                Log("turn of missile " + course.Id + " not shown: " + exception.Message);
            }
        int applied = 0;
        ExplosionMessage[] explosions = batch.Explosions ?? Array.Empty<ExplosionMessage>();
        for (int index = 0; index < explosions.Length; index++)
        {
            string reason;
            try
            {
                reason =
                    !ExplosionRelay ? "explosion.relay is off"
                    : index >= MaxExplosionsPerBatch
                        ? "more than " + MaxExplosionsPerBatch + " in a batch"
                    : Explode(explosions[index]);
            }
            catch (Exception exception)
            {
                reason = "failed here: " + exception.Message;
            }
            if (reason == null)
            {
                applied++;
                continue;
            }
            if (Interlocked.Increment(ref m_explosionsRefused) % 100 == 1)
                Log("explosion from " + batch.Source + " not applied: " + reason);
        }
        Interlocked.Add(ref m_explosionsApplied, applied);
        foreach (long id in batch.Ends ?? Array.Empty<long>())
            try
            {
                Impacts.Remove(id);
                EndOnClients(id);
                Interlocked.Increment(ref m_missileEndsApplied);
            }
            catch (Exception exception)
            {
                Log("end of missile " + id + " not shown: " + exception.Message);
            }
        foreach (DamageMessage damage in batch.Damage ?? Array.Empty<DamageMessage>())
            HeldDamage.Add(m_blastsDone, (batch.Source, damage));
        ShowDueDamage();
        return applied;
    }

    private static void ShowDueDamage()
    {
        while (HeldDamage.TryTake(m_frame, out (string Source, DamageMessage Message) due))
        {
            long started = Stopwatch.GetTimestamp();
            Show(due.Source, due.Message);
            AddCost(ref m_showTicks, ref m_showMaxTicks, started);
        }
    }

    private static void Show(string source, DamageMessage damage)
    {
        string reason;
        try
        {
            reason = ShowDamage(source, damage);
        }
        catch (Exception exception)
        {
            reason = "failed here: " + exception.Message;
        }
        if (reason != null && Interlocked.Increment(ref m_damageRefused) % 100 == 1)
            Log("damage of grid " + damage.Grid + " from " + source + " not shown: " + reason);
    }

    /// <summary>The transform from where the sender had the anchor grid to where this node has it now. A grid
    /// simulated here is taken by the SE-2853 rule, as in <see cref="Arrive"/>; a ghost as this node shows it.</summary>
    private static MatrixD Rebase(Anchor anchor)
    {
        if (anchor?.Pose is not { Length: 12 })
            return MatrixD.Identity;
        MatrixD shown = Mat(anchor.Pose);
        if (
            Ghosts.TryGetValue(anchor.Grid, out Ghost ghost)
            && ghost.Entity is { MarkedForClose: false } entity
        )
            return MatrixD.Invert(shown)
                * (
                    ghost.Motion is { Moving: true } motion
                        ? motion.Predict(out _, out _)
                        : entity.WorldMatrix
                );
        if (
            MyEntities.GetEntityById(anchor.Grid) is not MyCubeGrid { MarkedForClose: false } grid
            || IsGhost(grid)
        )
            return MatrixD.Identity;
        MatrixD now = grid.WorldMatrix;
        MatrixD truth = PoseAt(anchor.Grid, anchor.WallTicks, now, DateTime.UtcNow.Ticks) ?? now;
        bool asSeen =
            Vector3D.Distance(shown.Translation, truth.Translation)
            <= ClusterConfig.GetInt("ghost.hitToleranceCm") / 100.0;
        return MatrixD.Invert(asSeen ? shown : truth) * now;
    }

    /// <summary>Game thread: adds a peer's explosion as this node's own; null when done, else why not. Voxels are
    /// cut where it happened and come by the journal, so the server's copy leaves them alone; the clients get the
    /// flags as the first node's clients did.</summary>
    private static string Explode(ExplosionMessage message)
    {
        if (
            message.Center is not { Length: 3 }
            || message.VoxelCenter is not { Length: 3 }
            || message.Velocity is not { Length: 3 }
            || message.Direction is not (null or { Length: 3 })
            || message.Normal is not (null or { Length: 3 })
            // Zero is the small railgun slug's: no blast, only the hit effect.
            || !(message.Radius >= 0 && message.Radius <= MaxExplosionRadius)
            || !(message.Damage >= 0 && message.Damage < 1e9f)
            || !(message.PlayerDamage >= 0 && message.PlayerDamage < 1e9f)
        )
            return "malformed";
        MatrixD toNow = Rebase(message.Anchor);
        Vector3D center = Vector3D.Transform(Vec(message.Center), toNow);
        Vector3D voxelCenter = Vector3D.Transform(Vec(message.VoxelCenter), toNow);
        Vector3 velocity = (Vector3)Vector3D.TransformNormal(Vec(message.Velocity), toNow);
        MyExplosionFlags flags = (MyExplosionFlags)message.Flags;
        MyExplosionInfo info = new MyExplosionInfo
        {
            PlayerDamage = message.PlayerDamage,
            Damage = message.Damage,
            ExplosionSphere = new BoundingSphereD(center, message.Radius),
            StrengthImpulse = message.Impulse,
            ExplosionType = (MyExplosionTypeEnum)message.Type,
            ExplosionFlags = flags & ~MyExplosionFlags.AFFECT_VOXELS,
            LifespanMiliseconds = message.LifespanMs,
            ObjectsRemoveDelayInMiliseconds = message.RemoveDelayMs,
            ParticleScale = message.ParticleScale,
            VoxelCutoutScale = message.VoxelCutoutScale,
            Direction =
                message.Direction == null
                    ? null
                    : (Vector3)Vector3D.TransformNormal(Vec(message.Direction), toNow),
            DirectionNormal =
                message.Normal == null
                    ? null
                    : (Vector3)Vector3D.TransformNormal(Vec(message.Normal), toNow),
            VoxelExplosionCenter = voxelCenter,
            PlaySound = message.PlaySound,
            CheckIntersections = message.CheckIntersections,
            Velocity = velocity,
            OriginEntity = message.Origin,
            CustomEffect = message.Effect,
            CustomSound = message.Sound == null ? null : new MySoundPair(message.Sound),
            KeepAffectedBlocks = message.KeepAffectedBlocks,
            IgnoreFriendlyFireSetting = message.IgnoreFriendlyFire,
            EffectHitAngle = (MyObjectBuilder_MaterialPropertiesDefinition.EffectHitAngle)
                message.HitAngle,
            ShouldDetonateAmmo = message.DetonateAmmo,
            // The owner only names the attacker, so a ghost's block will do. A ghost as the hit or the excluded
            // entity would have the game work on its blocks.
            OwnerEntity = Here(message.Owner, ghosts: true),
            HitEntity = Here(message.Hit, ghosts: false),
            ExcludedEntity = Here(message.Excluded, ghosts: false),
        };
        if (message.Attacker != 0)
            BlastAttackers[center] = (message.Attacker, Environment.TickCount64);
        if (message.Attacker != 0 && message.Player)
            BodyCredit(center, message.Attacker);
        if (
            message.Core is { Length: 2 } core
            && core[0] >= 0
            && core[0] <= message.Damage
            && core[1] >= 0
            && core[1] <= message.Radius
        )
            BlastCores[center] = (
                new MyGridExplosion.MyRaycastDamageInfo(core[0], core[1]),
                Environment.TickCount64
            );
        // The game takes the delay in 16 ms steps, from the frame after this one.
        m_blastsDone = Math.Max(
            m_blastsDone,
            m_frame + Math.Clamp(message.RemoveDelayMs, 0, 1000) / 16 + 3
        );
        m_applyingRelayed = true;
        try
        {
            if (!MyExplosions.AddExplosion(ref info, updateSync: false))
                return "not allowed here";
        }
        finally
        {
            m_applyingRelayed = false;
        }
        MyMultiplayer.RaiseStaticEvent(
            _ => MyExplosions.ProxyExplosionRequest,
            new MyExplosionInfoSimplified
            {
                Damage = message.Damage,
                Center = center,
                Radius = (float)message.Radius,
                Type = info.ExplosionType,
                Flags = flags,
                VoxelCenter = voxelCenter,
                ParticleScale = message.ParticleScale,
                Velocity = velocity,
                IgnoreFriendlyFireSetting = message.IgnoreFriendlyFire,
                CustomEffect = message.Effect,
                CustomSound = message.Sound,
            },
            default(EndpointId),
            center
        );
        return null;
    }

    /// <summary>True for a ghost grid or a block of one while <c>ghost.inertBlocks</c> is on: it does not explode,
    /// takes no damage as an entity and is not removed as destroyed on this node, whatever explodes here.</summary>
    internal static bool Inert(MyEntity entity) =>
        IsGhost(entity) && ClusterConfig.GetBool("ghost.inertBlocks");

    private static MyEntity Here(long id, bool ghosts) =>
        id != 0
        && MyEntities.TryGetEntityById(id, out MyEntity entity)
        && !entity.MarkedForClose
        && (ghosts || !IsGhost(entity.GetTopMostParent() ?? entity))
            ? entity
            : null;

    /// <summary>Game thread: a missile simulated on another node turned. This node's clients turn their copy, placed
    /// relative to the grid it homes on as this node shows it.</summary>
    private static void Turn(CourseMessage course)
    {
        if (
            course.Velocity is not { Length: 3 }
            || course.Position is not { Length: 3 }
            || course.Forward is not { Length: 3 }
        )
            return;
        MatrixD toNow = Rebase(course.Anchor);
        MyMultiplayer.RaiseStaticEvent(
            _ => MyMissile.OnChangeTrajectory,
            course.Id,
            (Vector3)Vector3D.TransformNormal(Vec(course.Velocity), toNow),
            Vector3D.Transform(Vec(course.Position), toNow),
            (Vector3)Vector3D.TransformNormal(Vec(course.Forward), toNow)
        );
        Interlocked.Increment(ref m_missileTurnsApplied);
    }

    // ================================================================== wire

    internal sealed class WeaponBatch
    {
        public string Source { get; set; }
        public long Seq { get; set; }
        public MissileMessage[] Missiles { get; set; }
        public ExplosionMessage[] Explosions { get; set; }
        public CourseMessage[] Courses { get; set; }

        /// <summary>Missiles that ended on the sending node: the receiver's clients drop their copies.</summary>
        public long[] Ends { get; set; }

        /// <summary>Blocks of grids the sending node simulates that took damage or are gone, for the receiver's
        /// ghosts (GhostGrids.Damage.cs).</summary>
        public DamageMessage[] Damage { get; set; }

        /// <summary>SE-3032: damage to characters the receiving node simulates, from their ghosts on the sending
        /// node (GhostCharacters.Hits.cs).</summary>
        public GhostCharacters.HitMessage[] CharacterHits { get; set; }
    }

    internal sealed class WeaponAnswer
    {
        /// <summary>The missiles the node did not take; the others it flies now.</summary>
        public MissileRefusal[] Refused { get; set; }
        public int Explosions { get; set; }

        /// <summary>SE-3032: the character hits that were refused or that killed.</summary>
        public GhostCharacters.HitResult[] CharacterHits { get; set; }
    }

    internal sealed class MissileRefusal
    {
        public long Id { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>A grid as the sender has it: its id on the node that simulates it, its pose on the sender and the
    /// wall time of that pose.</summary>
    internal sealed class Anchor
    {
        public long Grid { get; set; }
        public double[] Pose { get; set; }
        public long WallTicks { get; set; }
    }

    internal sealed class CourseMessage
    {
        public long Id { get; set; }
        public double[] Velocity { get; set; }
        public double[] Position { get; set; }
        public double[] Forward { get; set; }
        public Anchor Anchor { get; set; }
    }

    /// <summary>MyExplosionInfo, with its entities by id.</summary>
    internal sealed class ExplosionMessage
    {
        public double[] Center { get; set; }
        public double Radius { get; set; }
        public float Damage { get; set; }
        public float PlayerDamage { get; set; }
        public float Impulse { get; set; }
        public int Type { get; set; }
        public int Flags { get; set; }
        public int LifespanMs { get; set; }
        public int RemoveDelayMs { get; set; }
        public float ParticleScale { get; set; }
        public float VoxelCutoutScale { get; set; }
        public double[] Direction { get; set; }
        public double[] Normal { get; set; }
        public double[] VoxelCenter { get; set; }
        public bool PlaySound { get; set; }
        public bool CheckIntersections { get; set; }
        public double[] Velocity { get; set; }
        public long Origin { get; set; }
        public string Effect { get; set; }
        public string Sound { get; set; }
        public bool KeepAffectedBlocks { get; set; }
        public bool IgnoreFriendlyFire { get; set; }
        public int HitAngle { get; set; }
        public bool DetonateAmmo { get; set; }
        public long Owner { get; set; }
        public long Hit { get; set; }
        public long Excluded { get; set; }

        /// <summary>The identity the damage counts for, 0 when unknown.</summary>
        public long Attacker { get; set; }

        /// <summary>SE-3032: a character's death by this explosion counts for <see cref="Attacker"/> as a player.</summary>
        public bool Player { get; set; }

        /// <summary>[damage, distance] a ray starts with that reaches the center, where the sender has the
        /// exploding block; null when the center is in the open.</summary>
        public float[] Core { get; set; }

        /// <summary>The grid the explosion is placed relative to: the receiver's grid inside the blast, else the
        /// grid that was hit.</summary>
        public Anchor Anchor { get; set; }
    }
}
