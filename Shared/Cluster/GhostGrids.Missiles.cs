using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: missiles cross to the node that simulates what they fly at. Rockets, shells, railgun slugs and torpedoes
/// are all <see cref="MyMissile"/>: they hit by Havok contact, and a ghost has no body, so on the shooter's node they
/// would fly through it. A missile whose seeker target is a ghost, or whose course enters a ghost's box with nothing
/// real in the way, is handed to the ghost's node (<see cref="HandOver"/>): that node builds the real missile and the
/// game's own code flies it, hits, penetrates and explodes. The sender closes its copy without telling its clients,
/// which keep flying the one they built at the launch, until the predicted impact or until the simulating node
/// reports the end. A refused or undelivered missile is put back where it was (<see cref="PutBack"/>). Missiles,
/// their ends and turns, and explosions travel in one batch per node and frame (GhostGrids.Weapons.cs).
/// </summary>
internal static partial class GhostGrids
{
    private const int CourseEveryFrames = 10;
    private const int MaxHops = 6;

    /// <summary>Per sending node. No missile weapon fires more than 2.3 a second (the large flare launcher), so 400
    /// weapons firing in the same second stay below it; the cap is against a peer gone wrong, and a missile over it
    /// flies on where it was.</summary>
    private const int MaxArrivalsPerSecond = 1000;
    private const int HoldFrames = 30;

    /// <summary>The game's own threshold for a seeker's turn (MySeekerMissileComponent.SYNC_HEADING_MIN_COS): 1 degree.</summary>
    private static readonly double TurnCos = Math.Cos(Math.PI / 180);

    /// <summary>What the cluster knows of a missile that crossed nodes, beyond the game's own state.</summary>
    private sealed class Flight
    {
        public long Launcher;

        /// <summary>The node it came from; back there it goes only when it would hit a ghost's block.</summary>
        public string From;

        /// <summary>The other nodes whose clients fly a copy: they hear of its end.</summary>
        public string[] Shown = Array.Empty<string>();
        public int Hops;

        /// <summary>The identity its damage counts for, 0 when unknown.</summary>
        public long Attacker;

        /// <summary>The nose direction the other nodes' clients know.</summary>
        public Vector3D Reported;

        /// <summary>No handover before this frame (after a refusal).</summary>
        public long HoldUntil;

        /// <summary>The state to set when the missile enters the scene here.</summary>
        public MissileMessage Restore;
    }

    /// <summary>Game thread: the missiles in the scene of this node.</summary>
    private static readonly Dictionary<long, MyMissile> Flying = new();

    /// <summary>Game thread: missile -> its flight, for the ones that arrived or were put back.</summary>
    private static readonly Dictionary<long, Flight> Flights = new();

    /// <summary>Game thread: missiles closed here for a handover, so their end is not reported.</summary>
    private static readonly HashSet<long> Leaving = new();

    /// <summary>Arrivals per source node in the current second.</summary>
    private static readonly Dictionary<string, (long Second, int Count)> ArrivalRate = new();

    /// <summary>Game thread: missile handed over -> the frame its course reaches a block of the ghost. The clients of
    /// this node drop their copy then, and don't see it fly through the hull until the end is reported.</summary>
    private static readonly Dictionary<long, long> Impacts = new();

    /// <summary>Game thread: the crossed missile whose explosion is being added (MyMissile.ExecuteExplosion).</summary>
    private static Flight m_exploding;

    private static readonly List<MyPhysics.HitInfo> m_courseHits = new();

    /// <summary>Game thread: inside the scene add of a missile, where it can't be closed yet.</summary>
    private static bool m_addingMissile;
    private static long m_missilesSent;
    private static long m_missilesAccepted;
    private static long m_missilesRefused;
    private static long m_missilesFailed;
    private static long m_missilesUnanswered;
    private static long m_missilesArrived;
    private static long m_missilesTurnedAway;
    private static long m_missilesPutBack;
    private static long m_missileEndsSent;
    private static long m_missileEndsApplied;
    private static long m_missileTurnsApplied;
    private static long m_missileLogMs;
    private static long m_missilesLogged;
    private static readonly List<object> RecentMissiles = new();

    private static bool MissileHandover => ClusterConfig.GetBool("missile.handover");

    // ================================================================== patches

    /// <summary>Game thread (MyMissile.OnAddedToScene postfix, server): restores a crossed missile's state and tests
    /// its course at once, so a railgun slug fired at a ghost next to it leaves in the frame it is launched in.</summary>
    internal static void MissileAdded(MyMissile missile)
    {
        Flying[missile.EntityId] = missile;
        if (Flights.TryGetValue(missile.EntityId, out Flight flight) && flight.Restore is { } state)
        {
            flight.Restore = null;
            missile.m_origin = Vec(state.Origin);
            missile.m_elapsedTime = state.ElapsedSeconds;
            missile.m_integrity = state.Integrity;
            if (missile.m_hasHealthPool)
                missile.m_healthPool = state.HealthPool;
        }
        if (!Any)
            return;
        m_addingMissile = true;
        try
        {
            Consider(missile);
        }
        finally
        {
            m_addingMissile = false;
        }
    }

    /// <summary>Game thread (MyMissiles.Return prefix): the missile ends here. One that crossed nodes is reported to
    /// the nodes whose clients still fly it; one closed for a handover is not.</summary>
    internal static void MissileReturned(MyMissile missile)
    {
        if (!missile.InScene)
            return;
        long id = missile.EntityId;
        Flying.Remove(id);
        if (!Leaving.Remove(id) && Flights.Remove(id, out Flight flight))
        {
            // Where the real missile ended, to compare with where a client's copy was last seen.
            RememberMissile(
                new
                {
                    id,
                    ended = true,
                    flownMeters = Math.Round(
                        Vector3D.Distance(missile.PositionComp.GetPosition(), missile.m_origin)
                    ),
                    exploded = missile.m_shouldExplode,
                    healthPool = missile.m_healthPool,
                }
            );
            ReportEnd(id, flight);
        }
    }

    private static void ReportEnd(long id, Flight flight)
    {
        // This node's clients as well: the game tells them through the launcher, which may not be here.
        if (flight.From != null)
            EndOnClients(id);
        foreach (string node in flight.Shown)
        {
            To(node).Ends.Add(id);
            Interlocked.Increment(ref m_missileEndsSent);
        }
    }

    /// <summary>Game thread (MyMissile.ExecuteExplosion prefix): the explosion added next is this missile's. One that
    /// crossed nodes shows it to the nodes whose clients fly a copy, and its blast counts for the shooter.</summary>
    internal static void MissileExploding(MyMissile missile)
    {
        if (!Flights.TryGetValue(missile.EntityId, out Flight flight))
            return;
        m_exploding = flight;
        if (flight.Attacker == 0)
            return;
        BlastAttackers[missile.PositionComp.GetPosition()] = (
            flight.Attacker,
            Environment.TickCount64
        );
        // SE-3032: a missile's owner entity is its shooter's character, which stayed on the first node. A turret's
        // owner who is offline has none, and the game counts the kill for nobody.
        if (
            flight.From != null
            && OnlinePlayersService.Cluster.Any(player => player.IdentityId == flight.Attacker)
        )
            BodyCredit(missile.PositionComp.GetPosition(), flight.Attacker);
    }

    internal static void MissileExploded() => m_exploding = null;

    /// <summary>Game thread: the nose of a crossed missile turned by a degree since the last report (a seeker's
    /// turn, a ricochet). The game sends that to this node's clients; the nodes whose clients fly a copy hear of
    /// it here. Read from the missile each frame, because the game's own send is too small a method to patch.</summary>
    private static void ReportTurn(MyMissile missile, Flight flight)
    {
        Vector3D forward = missile.WorldMatrix.Forward;
        bool first = flight.Reported == Vector3D.Zero;
        if (!first && Vector3D.Dot(forward, flight.Reported) >= TurnCos)
            return;
        flight.Reported = forward;
        if (first)
            return;
        Vector3 velocity = missile.m_linearVelocity;
        Vector3D position = missile.PositionComp.GetPosition();
        MyEntities.TryGetEntityById(missile.m_targetEntityId, out MyEntity target);
        CourseMessage course = new CourseMessage
        {
            Id = missile.EntityId,
            Velocity = Raw(velocity),
            Position = Raw(position),
            Forward = Raw(forward),
            Anchor = (target?.GetTopMostParent() ?? target) is MyCubeGrid grid
                ? AnchorOf(grid)
                : null,
        };
        foreach (string node in flight.Shown)
            To(node).Courses.Add(course);
    }

    /// <summary>Game thread, every frame: each missile's course every few frames, while the node shows a ghost.</summary>
    private static void TickMissiles()
    {
        if (Flying.Count > 0)
        {
            List<long> gone = null;
            foreach ((long id, MyMissile missile) in Flying.ToArray())
                if (missile.Closed || !missile.InScene)
                    (gone ??= new List<long>()).Add(id);
                else
                    try
                    {
                        if (Flights.TryGetValue(id, out Flight shown) && shown.Shown.Length > 0)
                            ReportTurn(missile, shown);
                        if (Any && (m_frame + id) % CourseEveryFrames == 0)
                            Consider(missile);
                    }
                    catch (Exception exception)
                    {
                        Failed("missile", id, exception);
                    }
            foreach (long id in gone ?? Enumerable.Empty<long>())
            {
                // Closed without MyMissiles.Return: its end is reported all the same.
                Flying.Remove(id);
                if (!Leaving.Remove(id) && Flights.Remove(id, out Flight flight))
                    ReportEnd(id, flight);
            }
        }
        if (Impacts.Count > 0)
            foreach ((long id, long frame) in Impacts.ToArray())
                if (m_frame >= frame)
                {
                    Impacts.Remove(id);
                    EndOnClients(id);
                }
        FlushWeapons();
        // A line every ten seconds while missiles cross, not one per missile.
        long now = Environment.TickCount64;
        long crossed =
            Interlocked.Read(ref m_missilesSent) + Interlocked.Read(ref m_missilesArrived);
        if (now - m_missileLogMs < 10_000 || crossed == m_missilesLogged)
            return;
        m_missileLogMs = now;
        m_missilesLogged = crossed;
        Log("missiles " + JsonSerializer.Serialize(MissileCounters()));
    }

    // ================================================================== sender

    private static void Consider(MyMissile missile)
    {
        long id = missile.EntityId;
        if (
            !MissileHandover
            || missile.MarkedForClose
            || missile.m_shouldExplode
            || missile.m_collidedEntity != null
            || Leaving.Contains(id)
        )
            return;
        Flights.TryGetValue(id, out Flight flight);
        if (flight != null && (flight.Hops >= MaxHops || m_frame < flight.HoldUntil))
            return;
        if (Course(missile, flight?.From) is { } ghost)
            HandOver(missile, ghost, flight);
    }

    /// <summary>The ghost the missile is on its way to: its seeker's target, or the first ghost whose box its course
    /// enters within its remaining range with nothing real before it. The course is taken in the ghost's moving
    /// frame, so a shot that leads a moving ghost counts.</summary>
    private static Ghost Course(MyMissile missile, string from)
    {
        MyMissileAmmoDefinition ammo = missile.m_missileAmmoDefinition;
        if (
            missile.m_targetEntityId != 0
            && MyEntities.TryGetEntityById(missile.m_targetEntityId, out MyEntity target)
            && !target.MarkedForClose
        )
            // A seeker follows its target: to the target's node, and nowhere else while the target is real here.
            return
                ByEntity.TryGetValue((target.GetTopMostParent() ?? target).EntityId, out Ghost aim)
                && aim.Entity is { MarkedForClose: false }
                ? aim
                : null;
        Vector3D position = missile.PositionComp.GetPosition();
        Vector3D velocity = missile.m_linearVelocity;
        double speed = Math.Max(velocity.Length(), ammo.DesiredSpeed);
        if (speed < 1)
            return null;
        Vector3D direction =
            velocity.LengthSquared() > 1e-6
                ? Vector3D.Normalize(velocity)
                : missile.WorldMatrix.Forward;
        velocity = direction * speed;
        double range = missile.m_maxTrajectory - Vector3D.Distance(position, missile.m_origin);
        if (missile.m_lifetime > 0)
            range = Math.Min(range, (missile.m_lifetime - missile.m_elapsedTime) * speed);
        if (range <= 0)
            return null;
        double seconds = range / speed;
        double margin =
            ClusterConfig.GetInt("missile.courseMarginMeters") + ammo.MissileExplosionRadius;
        Ghost best = null;
        double bestSeconds = double.MaxValue;
        foreach (Ghost ghost in ByEntity.Values)
        {
            if (ghost.Entity is not { MarkedForClose: false } grid)
                continue;
            Vector3 moving = Vector3.Zero;
            if (ghost.Motion is { Moving: true } motion)
                motion.Predict(out moving, out _);
            Vector3D relative = velocity - moving;
            double closing = Math.Max(relative.Length(), 1e-3);
            LineD line = new LineD(position, position + relative * seconds);
            BoundingBoxD box = grid.PositionComp.WorldAABB.GetInflated(margin);
            if (!box.Intersects(ref line, out double entry) || entry / closing >= bestSeconds)
                continue;
            // Inside the box already (fired from next to the grid), or back to the node it came from: only for a hit.
            // A near miss would cross for nothing there, and bounce between two interleaved fleets.
            if (entry <= 0 || ghost.Source == from)
            {
                if (BlockHit(grid, line.From, line.To) is not { } hit)
                    continue;
                entry = Vector3D.Distance(position, hit);
                if (entry / closing >= bestSeconds)
                    continue;
            }
            best = ghost;
            bestSeconds = entry / closing;
        }
        if (best == null)
            return null;
        return Blocked(position, position + velocity * bestSeconds) ? null : best;
    }

    /// <summary>Something with a body lies on the missile's way: it will hit that here first.</summary>
    private static bool Blocked(Vector3D from, Vector3D to)
    {
        if (Vector3D.DistanceSquared(from, to) < 0.25)
            return false;
        m_courseHits.Clear();
        MyPhysics.CastRay(from, to, m_courseHits);
        foreach (MyPhysics.HitInfo hit in m_courseHits)
            if (hit.HkHitInfo.GetHitEntity() is MyEntity entity && entity is not MyAmmoBase)
            {
                m_courseHits.Clear();
                return true;
            }
        m_courseHits.Clear();
        return false;
    }

    /// <summary>Game thread: captures the missile, closes the copy here and posts it to the ghost's node. Inside the
    /// scene add the entity can't be closed: its body leaves the Havok world at once and the next tick closes it.</summary>
    private static void HandOver(MyMissile missile, Ghost ghost, Flight flight)
    {
        long id = missile.EntityId;
        bool moving = ghost.Motion is { Moving: true };
        MatrixD forward = missile.WorldMatrix;
        MissileMessage message = new MissileMessage
        {
            Id = id,
            Source = NodeId,
            Weapon = ((MyDefinitionId)missile.WeaponDefinitionId).ToString(),
            Magazine = ((MyDefinitionId)missile.AmmoMagazineId).ToString(),
            // MyAmmoBase.Start moves a new missile this far along its nose.
            Position = Raw(forward.Translation - forward.Forward * missile.m_ammoOffsetSize),
            Forward = Raw(forward.Forward),
            Up = Raw(forward.Up),
            Velocity = Raw(missile.m_linearVelocity),
            Owner = missile.m_owner,
            OriginEntity = missile.m_originEntity,
            Launcher = missile.m_launcherId,
            Target = missile.m_targetEntityId,
            HealthPool = missile.m_healthPool,
            Integrity = missile.m_integrity,
            Origin = Raw(missile.m_origin),
            ElapsedSeconds = missile.m_elapsedTime,
            Grid = ghost.SourceGrid,
            Displayed = Mat(moving ? ghost.Motion.Predict(out _, out _) : ghost.Entity.WorldMatrix),
            WallTicks =
                moving || ghost.PlacedTicks == 0 ? DateTime.UtcNow.Ticks : ghost.PlacedTicks,
            Hops = flight?.Hops ?? 0,
            Shown = (flight?.Shown ?? Array.Empty<string>()).Append(NodeId).Distinct().ToArray(),
            Attacker = flight?.Attacker ?? Attacker(missile),
        };
        Leaving.Add(id);
        Flights.Remove(id);
        if (!m_addingMissile)
            MyMissiles.Static.Return(missile);
        else
        {
            if (missile.Physics != null)
                missile.Physics.Enabled = false;
            Post(() =>
            {
                if (missile.Closed || !missile.InScene)
                    Leaving.Remove(id);
                else
                    MyMissiles.Static.Return(missile);
            });
        }
        Interlocked.Increment(ref m_missilesSent);
        To(ghost.Source).Missiles.Add(message);
        if (Impact(missile, ghost) is { } frames)
            Impacts[id] = m_frame + frames;
    }

    /// <summary>The identity a missile's damage counts for: its owner, as the game takes it, or the launcher's.</summary>
    private static long Attacker(MyMissile missile) =>
        MySession.Static.Players.TryGetIdentity(missile.m_owner) != null
            ? missile.m_owner
            : MySlimBlock.GetAttackerIdentityId(missile.m_launcherId);

    /// <summary>The frames until the missile's course reaches a block of the ghost, null when it passes the blocks.</summary>
    private static int? Impact(MyMissile missile, Ghost ghost)
    {
        Vector3 moving = Vector3.Zero;
        if (ghost.Motion is { Moving: true } motion)
            motion.Predict(out moving, out _);
        Vector3D position = missile.PositionComp.GetPosition();
        Vector3D relative = (Vector3D)missile.m_linearVelocity - moving;
        double closing = relative.Length();
        if (closing < 1)
            return null;
        Vector3D end = position + relative / closing * missile.m_maxTrajectory;
        return BlockHit(ghost.Entity, position, end) is { } hit
            ? (int)Math.Ceiling(Vector3D.Distance(position, hit) / closing * 60)
            : null;
    }

    /// <summary>Pool thread: the answer to the batch the missiles left in, or none (<paramref name="failure"/>). The
    /// ones the node did not take fly on here, two frames on: the copy closed for the handover holds the entity id
    /// until its frame ends. Without an answer they do so only when the node can't have them
    /// (<paramref name="undelivered"/>). Otherwise it may have applied the batch, or do so later: put back here they
    /// would hit twice, so they are given up on this node.</summary>
    private static void MissilesAnswered(
        string node,
        MissileMessage[] missiles,
        WeaponAnswer answer,
        bool undelivered,
        string failure
    )
    {
        if (answer == null && !undelivered)
        {
            Interlocked.Add(ref m_missilesUnanswered, missiles.Length);
            Log(
                missiles.Length
                    + " missile(s) handed to "
                    + node
                    + " without an answer, not put back here: "
                    + failure
            );
            return;
        }
        Dictionary<long, string> refused = (
            answer?.Refused ?? Array.Empty<MissileRefusal>()
        ).ToDictionary(refusal => refusal.Id, refusal => refusal.Reason ?? "refused");
        List<MissileMessage> back = new List<MissileMessage>();
        string why = failure;
        foreach (MissileMessage message in missiles)
        {
            string reason = null;
            if (answer != null && !refused.TryGetValue(message.Id, out reason))
            {
                Interlocked.Increment(ref m_missilesAccepted);
                RememberMissile(
                    new
                    {
                        id = message.Id,
                        to = node,
                        ammo = message.Magazine,
                    }
                );
                continue;
            }
            Interlocked.Increment(
                ref answer == null ? ref m_missilesFailed : ref m_missilesRefused
            );
            why = reason ?? why;
            back.Add(message);
        }
        if (back.Count == 0)
            return;
        Log(back.Count + " missile(s) not taken by " + node + ", they fly on here: " + why);
        MySandboxGame.Static?.Invoke(
            () => back.ForEach(PutBack),
            "ClusterMissilePutBack",
            (MySession.Static?.GameplayFrameCounter ?? 0) + 2
        );
    }

    /// <summary>Game thread: the missile nobody took flies on here from the state it left in. The clients of this
    /// node never dropped theirs, so it is added without the launcher's event.</summary>
    private static void PutBack(MissileMessage message)
    {
        if (MyMissiles.Static == null)
            return;
        if (MyEntities.EntityExists(message.Id))
        {
            Log("missile " + message.Id + " lost: its entity id is still taken here");
            return;
        }
        Interlocked.Increment(ref m_missilesPutBack);
        Impacts.Remove(message.Id);
        Flights[message.Id] = new Flight
        {
            Launcher = message.Launcher,
            Attacker = message.Attacker,
            Shown = message.Shown.Where(node => node != NodeId).ToArray(),
            Hops = message.Hops,
            HoldUntil = m_frame + HoldFrames,
            Restore = message,
        };
        MyMissiles.Static.Add(Builder(message));
    }

    private static MyObjectBuilder_Missile Builder(MissileMessage message)
    {
        MyDefinitionId.TryParse(message.Weapon, out MyDefinitionId weapon);
        MyDefinitionId.TryParse(message.Magazine, out MyDefinitionId magazine);
        MyObjectBuilder_Missile builder =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Missile>();
        builder.EntityId = message.Id;
        builder.WeaponDefinitionId = weapon;
        builder.AmmoMagazineId = magazine;
        builder.PersistentFlags |=
            MyPersistentEntityFlags2.Enabled | MyPersistentEntityFlags2.InScene;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            Vec(message.Position),
            (Vector3)Vec(message.Forward),
            (Vector3)Vec(message.Up)
        );
        builder.LinearVelocity = (Vector3)Vec(message.Velocity);
        builder.Owner = message.Owner;
        builder.OriginEntity = message.OriginEntity;
        builder.LauncherId = message.Launcher;
        builder.TargetEntityId = message.Target;
        builder.HealthPool = message.HealthPool;
        builder.Integrity = message.Integrity;
        return builder;
    }

    // ================================================================== receiver

    /// <summary>The checks that need no game state. A node trusts its peers, but a bug in one must
    /// not flood another with missiles.</summary>
    private static string Admit(MissileMessage message)
    {
        if (!MissileHandover)
            return "missile.handover is off";
        if (
            string.IsNullOrEmpty(message.Source)
            || message.Source == NodeId
            || message.Shown == null
            || message.Position is not { Length: 3 }
            || message.Forward is not { Length: 3 }
            || message.Up is not { Length: 3 }
            || message.Velocity is not { Length: 3 }
            || message.Origin is not { Length: 3 }
            || message.Displayed is not { Length: 12 }
        )
            return "malformed";
        if (message.Hops >= MaxHops)
            return "too many hops";
        long second = Environment.TickCount64 / 1000;
        lock (ArrivalRate)
        {
            ArrivalRate.TryGetValue(message.Source, out (long Second, int Count) rate);
            if (rate.Second != second)
                rate = (second, 0);
            if (rate.Count >= MaxArrivalsPerSecond)
                return "more than "
                    + MaxArrivalsPerSecond
                    + " missiles a second from "
                    + message.Source;
            ArrivalRate[message.Source] = (second, rate.Count + 1);
        }
        return null;
    }

    /// <summary>Game thread: builds the missile here; null when done, else why not. It is placed relative to the grid
    /// it flies at as it was relative to the pose the sender showed, by the SE-2853 rule: as the sender saw it while
    /// that pose was within <c>ghost.hitToleranceCm</c> of the truth then, else by the true past pose.</summary>
    private static string Arrive(MissileMessage message)
    {
        if (MyMissiles.Static == null)
            return "no session";
        if (
            !MyDefinitionId.TryParse(message.Weapon, out MyDefinitionId weaponId)
            || !MyDefinitionId.TryParse(message.Magazine, out MyDefinitionId magazineId)
            || !MyDefinitionManager.Static.TryGetWeaponDefinition(weaponId, out _)
            || !MyDefinitionManager.Static.TryGetDefinition(
                magazineId,
                out MyAmmoMagazineDefinition magazine
            )
            || !MyDefinitionManager.Static.TryGetAmmoDefinition(
                magazine.AmmoDefinitionId,
                out MyAmmoDefinition definition
            )
            || definition is not MyMissileAmmoDefinition ammo
        )
            return "no missile ammunition " + message.Magazine + " for " + message.Weapon;
        if (MyEntities.EntityExists(message.Id))
            return "entity " + message.Id + " exists here";
        if (
            MyEntities.GetEntityById(message.Grid) is not MyCubeGrid grid
            || grid.MarkedForClose
            || IsGhost(grid)
        )
            return "grid " + message.Grid + " is not simulated here";
        Vector3D position = Vec(message.Position);
        Vector3D origin = Vec(message.Origin);
        Vector3D velocity = Vec(message.Velocity);
        BoundingSphereD volume = grid.PositionComp.WorldVolume;
        float reach = ammo.MaxTrajectory;
        if (
            Vector3D.Distance(position, origin) > reach + 10
            || Vector3D.Distance(position, volume.Center) > reach + volume.Radius + 200
        )
            return "out of the ammunition's range";
        if (velocity.Length() > ammo.DesiredSpeed * 1.1 + 200)
            return "faster than the ammunition";

        MatrixD now = grid.WorldMatrix;
        MatrixD displayed = Mat(message.Displayed);
        MatrixD truth = PoseAt(message.Grid, message.WallTicks, now, DateTime.UtcNow.Ticks) ?? now;
        double error = Vector3D.Distance(displayed.Translation, truth.Translation);
        bool asSeen = error <= ClusterConfig.GetInt("ghost.hitToleranceCm") / 100.0;
        MatrixD toNow = MatrixD.Invert(asSeen ? displayed : truth) * now;
        double shift = Vector3D.Distance(Vector3D.Transform(position, toNow), position);
        message.Position = Raw(Vector3D.Transform(position, toNow));
        message.Origin = Raw(Vector3D.Transform(origin, toNow));
        message.Forward = Raw(Vector3D.TransformNormal(Vec(message.Forward), toNow));
        message.Up = Raw(Vector3D.TransformNormal(Vec(message.Up), toNow));
        message.Velocity = Raw(Vector3D.TransformNormal(velocity, toNow));

        // The launcher is a block of this node's ghost of the shooter's grid, with the same id: its event builds the
        // missile here and on this node's clients. Clients that fly it already get no second one.
        IMyMissileGunObject launcher = message.Shown.Contains(NodeId) ? null : Launcher(message);
        bool show = launcher != null;
        Flights[message.Id] = new Flight
        {
            Launcher = message.Launcher,
            From = message.Source,
            Shown = message.Shown.Where(node => node != NodeId).ToArray(),
            Hops = message.Hops + 1,
            Attacker = message.Attacker,
            Restore = message,
        };
        MyObjectBuilder_Missile builder = Builder(message);
        try
        {
            if (show)
                launcher.ShootMissile(builder);
            else
                MyMissiles.Static.Add(builder);
        }
        catch (Exception exception)
        {
            // The launcher's event adds the missile before anything else: what failed is the ghost block's own part.
            Log("missile " + message.Id + ": the launcher's event failed: " + exception.Message);
        }
        Interlocked.Increment(ref m_missilesArrived);
        RememberMissile(
            new
            {
                id = message.Id,
                from = message.Source,
                ammo = message.Magazine,
                grid = message.Grid,
                placed = asSeen ? "as seen" : "true pose",
                errorMeters = Math.Round(error, 2),
                shiftMeters = Math.Round(shift, 2),
                shown = show,
            }
        );
        return null;
    }

    /// <summary>The block whose shoot event shows the missile to this node's clients: the launcher on this node's
    /// ghost of the shooter's grid, else any missile weapon of that ghost. A shell ghost has only the blocks of the
    /// hull's outside, and the clients take the missile's place and course from the event, not from the block.</summary>
    private static IMyMissileGunObject Launcher(MissileMessage message)
    {
        if (MyEntities.GetEntityById(message.Launcher) is IMyMissileGunObject launcher)
            return launcher;
        MyEntities.TryGetEntityById(message.OriginEntity, out MyEntity origin);
        return (origin?.GetTopMostParent() ?? origin) is MyCubeGrid grid
            ? grid.GetFatBlocks().OfType<IMyMissileGunObject>().FirstOrDefault()
            : null;
    }

    // ================================================================== end

    /// <summary>Game thread: this node's clients drop the copy they fly. The hand launcher's static event does it
    /// for any missile, also when its launcher is gone.</summary>
    private static void EndOnClients(long id) =>
        MyMultiplayer.RaiseStaticEvent(_ => MyAutomaticRifleGun.OnRemoveMissile, id);

    // ================================================================== status

    private static void RememberMissile(object entry)
    {
        lock (RecentMissiles)
        {
            RecentMissiles.Add(entry);
            if (RecentMissiles.Count > 50)
                RecentMissiles.RemoveAt(0);
        }
    }

    private static object MissileCounters() =>
        new
        {
            sent = Interlocked.Read(ref m_missilesSent),
            accepted = Interlocked.Read(ref m_missilesAccepted),
            refused = Interlocked.Read(ref m_missilesRefused),
            failed = Interlocked.Read(ref m_missilesFailed),
            unanswered = Interlocked.Read(ref m_missilesUnanswered),
            putBack = Interlocked.Read(ref m_missilesPutBack),
            arrived = Interlocked.Read(ref m_missilesArrived),
            turnedAway = Interlocked.Read(ref m_missilesTurnedAway),
            endsSent = Interlocked.Read(ref m_missileEndsSent),
            endsApplied = Interlocked.Read(ref m_missileEndsApplied),
            turnsApplied = Interlocked.Read(ref m_missileTurnsApplied),
            bodyBlasts = BodyBlastStatus(),
            explosionsSent = Interlocked.Read(ref m_explosionsSent),
            explosionsLost = Interlocked.Read(ref m_explosionsLost),
            explosionsApplied = Interlocked.Read(ref m_explosionsApplied),
            explosionsRefused = Interlocked.Read(ref m_explosionsRefused),
            damageCellsSent = Interlocked.Read(ref m_damageCellsSent),
            damageCellsReceived = Interlocked.Read(ref m_damageCellsReceived),
            damageCellsApplied = Interlocked.Read(ref m_damageCellsApplied),
            damageCellsSame = Interlocked.Read(ref m_damageCellsSame),
            damageRefused = Interlocked.Read(ref m_damageRefused),
            feedMs = Us(Interlocked.Read(ref m_feedTicks)) / 1000,
            feedMaxMs = Us(Interlocked.Read(ref m_feedMaxTicks)) / 1000,
            feedShowMs = Us(Interlocked.Read(ref m_showTicks)) / 1000,
            feedShowMaxMs = Us(Interlocked.Read(ref m_showMaxTicks)) / 1000,
            blocksSent = Interlocked.Read(ref m_blocksSent),
            blocksBuilt = Interlocked.Read(ref m_blocksBuilt),
            blocksRefused = Interlocked.Read(ref m_blocksRefused),
            settingsSent = Interlocked.Read(ref m_settingsSent),
            settingsBytes = Interlocked.Read(ref m_settingsBytes),
            settingsShown = Interlocked.Read(ref m_settingsShown),
        };

    /// <summary>GET /cluster/ghost-missiles: the counters of both sides, the missiles in the scene here and the last 50
    /// handovers.</summary>
    internal static object MissileStatus(bool reset)
    {
        (int flying, int crossed) = MySandboxGameInvoke(() => (Flying.Count, Flights.Count));
        object status;
        lock (RecentMissiles)
            status = new
            {
                enabled = MissileHandover,
                explosions = ExplosionRelay,
                damage = DamageFeed,
                flying,
                crossed,
                counters = MissileCounters(),
                recent = RecentMissiles.ToArray(),
            };
        if (!reset)
            return status;
        Interlocked.Exchange(ref m_missilesSent, 0);
        Interlocked.Exchange(ref m_missilesAccepted, 0);
        Interlocked.Exchange(ref m_missilesRefused, 0);
        Interlocked.Exchange(ref m_missilesFailed, 0);
        Interlocked.Exchange(ref m_missilesUnanswered, 0);
        Interlocked.Exchange(ref m_missilesPutBack, 0);
        Interlocked.Exchange(ref m_missilesArrived, 0);
        Interlocked.Exchange(ref m_missilesTurnedAway, 0);
        Interlocked.Exchange(ref m_missileEndsSent, 0);
        Interlocked.Exchange(ref m_missileEndsApplied, 0);
        Interlocked.Exchange(ref m_missileTurnsApplied, 0);
        BodyBlastReset();
        Interlocked.Exchange(ref m_explosionsSent, 0);
        Interlocked.Exchange(ref m_explosionsLost, 0);
        Interlocked.Exchange(ref m_explosionsApplied, 0);
        Interlocked.Exchange(ref m_explosionsRefused, 0);
        Interlocked.Exchange(ref m_damageCellsSent, 0);
        Interlocked.Exchange(ref m_damageCellsReceived, 0);
        Interlocked.Exchange(ref m_damageCellsApplied, 0);
        Interlocked.Exchange(ref m_damageCellsSame, 0);
        Interlocked.Exchange(ref m_damageRefused, 0);
        Interlocked.Exchange(ref m_feedTicks, 0);
        Interlocked.Exchange(ref m_feedMaxTicks, 0);
        Interlocked.Exchange(ref m_showTicks, 0);
        Interlocked.Exchange(ref m_showMaxTicks, 0);
        Interlocked.Exchange(ref m_blocksSent, 0);
        Interlocked.Exchange(ref m_blocksBuilt, 0);
        Interlocked.Exchange(ref m_blocksRefused, 0);
        Interlocked.Exchange(ref m_settingsSent, 0);
        Interlocked.Exchange(ref m_settingsBytes, 0);
        Interlocked.Exchange(ref m_settingsShown, 0);
        lock (RecentMissiles)
            RecentMissiles.Clear();
        return status;
    }

    /// <summary>Unrounded, unlike <see cref="Vec(Vector3D)"/>: a nose direction rounded to millimeters would turn.</summary>
    private static double[] Raw(Vector3D v) => new[] { v.X, v.Y, v.Z };

    internal sealed class MissileMessage
    {
        public long Id { get; set; }
        public string Source { get; set; }
        public string Weapon { get; set; }
        public string Magazine { get; set; }
        public double[] Position { get; set; }
        public double[] Forward { get; set; }
        public double[] Up { get; set; }
        public double[] Velocity { get; set; }
        public long Owner { get; set; }
        public long OriginEntity { get; set; }
        public long Launcher { get; set; }
        public long Target { get; set; }
        public float HealthPool { get; set; }
        public float Integrity { get; set; }
        public double[] Origin { get; set; }
        public float ElapsedSeconds { get; set; }

        /// <summary>The grid the missile flies at, simulated on the receiving node.</summary>
        public long Grid { get; set; }

        /// <summary>The pose of that grid's ghost on the sending node, and the wall time it shows.</summary>
        public double[] Displayed { get; set; }
        public long WallTicks { get; set; }
        public int Hops { get; set; }

        /// <summary>The nodes whose clients fly a copy of the missile.</summary>
        public string[] Shown { get; set; }

        /// <summary>The identity its damage counts for, 0 when unknown.</summary>
        public long Attacker { get; set; }
    }
}
