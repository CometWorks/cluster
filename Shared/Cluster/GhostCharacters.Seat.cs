using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.ClientStates;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ModAPI;
using VRage.Network;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: the pilot in a ghost's seat. A ghost grid is built with empty seats (SE-2955). For every watched
/// character its node reports seated (<see cref="Seats"/>), this node builds a puppet: a character with an entity id
/// of its own, known as a ghost character, attached to the ghost's cockpit by the game's own
/// <c>MyCockpit.AttachPilot</c>. Stock clients then show it seated by their own code. The puppet has no controller,
/// so it takes no control of the ship, and a ghost cockpit never updates, so it uses no power or oxygen.
///
/// The puppet closes before anything that would eject it or meet the body: when its grid's entity closes (a rebuild,
/// a takeover built again, the ghost leaving view), when the grid starts in place (<see cref="ClearSeats"/>), when
/// its seat's block is removed from the ghost (<see cref="ClearSeat"/>), when the character leaves the seat, and
/// while the character's own entity is on this node.
/// <c>ghostCharacter.pilots=false</c> leaves the seats empty.
/// </summary>
internal static partial class GhostCharacters
{
    private sealed class SeatPilot
    {
        public Seat Seat;
        public byte[] Builder;
        public bool Fetching;
        public long NextFetchMs;
        public Ghost Puppet;
        public MyCockpit Cockpit;
        public bool Standing;
        public long StoodSinceMs;
    }

    /// <summary>Game thread: source character id -> its seat here.</summary>
    private static readonly Dictionary<long, SeatPilot> Pilots = new();
    private static int m_pilotCount;
    private static long m_pilotsBuilt,
        m_pilotsClosed,
        m_pilotsStood,
        m_pilotAttachTimeouts,
        m_pilotAttachFailures,
        m_pilotFetchErrors,
        m_pilotErrors,
        m_nextPilotLogMs;
    private const long ErrorRetryMs = 30_000;

    private static bool PilotsEnabled => Enabled && ClusterConfig.GetBool("ghostCharacter.pilots");

    /// <summary>Any thread: some seat of a ghost has a puppet.</summary>
    internal static bool AnyPilot => Volatile.Read(ref m_pilotCount) != 0;

    /// <summary>Every game frame on a regular node, after <see cref="Tick"/>.</summary>
    internal static void TickPilots()
    {
        if (Seats.Count == 0 && Pilots.Count == 0)
            return;
        bool enabled = PilotsEnabled;
        foreach (SeatPilot pilot in Pilots.Values.ToArray())
            if (!Seats.TryGetValue(pilot.Seat.Character, out Seat now) || now != pilot.Seat)
            {
                Pilots.Remove(pilot.Seat.Character);
                Guarded(pilot, () => ClosePuppet(pilot));
            }
        if (enabled)
            foreach (Seat seat in Seats.Values)
                if (!Pilots.ContainsKey(seat.Character))
                    Pilots[seat.Character] = new SeatPilot { Seat = seat };
        long nowMs = Environment.TickCount64;
        long maxStandMs = ClusterConfig.GetInt("ghostCharacter.pilotAttachMs");
        foreach (SeatPilot pilot in Pilots.Values)
            Guarded(
                pilot,
                () =>
                {
                    // Twice: a puppet built this frame sits this frame when no client has the grid yet.
                    for (
                        int pass = 0;
                        pass < 2 && Advance(pilot, enabled, nowMs, maxStandMs);
                        pass++
                    ) { }
                }
            );
    }

    /// <summary>What goes wrong with one seat (a character of a mod that doesn't load here) stays with that seat: it
    /// is empty and left alone for a while. The other seats and the rest of the node's frame go on, among them the
    /// steps that settle who owns a body.</summary>
    private static void Guarded(SeatPilot pilot, Action step)
    {
        try
        {
            step();
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref m_pilotErrors);
            LogPilotError("pilot of character " + pilot.Seat.Character + " failed: " + exception);
            pilot.Builder = null;
            pilot.NextFetchMs = Environment.TickCount64 + ErrorRetryMs;
            MyCharacter puppet = pilot.Puppet?.Entity;
            try
            {
                ClosePuppet(pilot);
                // An attach that broke off half way: no handler of the cockpit empties the seat.
                if (
                    puppet != null
                    && SeatOf(pilot.Seat) is { } cockpit
                    && cockpit.m_pilot == puppet
                )
                    cockpit.m_pilot = null;
            }
            catch (Exception closing)
            {
                LogPilotError(
                    "puppet of character " + pilot.Seat.Character + " did not close: " + closing
                );
            }
        }
    }

    /// <summary>Any thread: at most one line in 10 s for all seats together; the counters of
    /// <see cref="PilotStatus"/> have them all. A seat that is filled writes none: a ship with many pilots is built
    /// again often.</summary>
    private static void LogPilotError(string text)
    {
        long now = Environment.TickCount64;
        long next = Interlocked.Read(ref m_nextPilotLogMs);
        if (
            now >= next
            && Interlocked.CompareExchange(ref m_nextPilotLogMs, now + 10_000, next) == next
        )
            Log(text);
    }

    /// <summary>One step for a seat. True when another step may follow in the same frame.</summary>
    private static bool Advance(SeatPilot pilot, bool enabled, long nowMs, long maxStandMs)
    {
        MyCockpit cockpit = SeatOf(pilot.Seat);
        MyCharacter puppet = pilot.Puppet?.Entity;
        bool clientsHaveGrid = false,
            clientsHavePuppet = false;
        if (cockpit != null && puppet != null && pilot.Cockpit == null)
            Clients(cockpit.CubeGrid, puppet, out clientsHaveGrid, out clientsHavePuppet);
        GhostSeatPlan.Step step = GhostSeatPlan.Next(
            new GhostSeatPlan.Facts(
                Enabled: enabled,
                BodyHere: MyEntities.EntityExists(pilot.Seat.Character),
                SeatShown: cockpit != null,
                SeatFree: cockpit?.Pilot == null || cockpit.Pilot == puppet,
                HasBuilder: pilot.Builder != null,
                Fetching: pilot.Fetching || nowMs < pilot.NextFetchMs,
                HasPuppet: puppet != null,
                Attached: pilot.Cockpit != null && pilot.Cockpit == cockpit,
                Standing: pilot.Standing,
                ClientsHaveGrid: clientsHaveGrid,
                ClientsHavePuppet: clientsHavePuppet,
                StoodMs: pilot.Standing ? nowMs - pilot.StoodSinceMs : 0,
                MaxStandMs: maxStandMs
            )
        );
        switch (step)
        {
            case GhostSeatPlan.Step.Close:
                ClosePuppet(pilot);
                return false;
            case GhostSeatPlan.Step.Fetch:
                Fetch(pilot, nowMs);
                return false;
            case GhostSeatPlan.Step.Build:
                return BuildPuppet(pilot, cockpit);
            case GhostSeatPlan.Step.Stand:
                // Out of the way of everything on this node: it is only there for the clients to get it.
                if (puppet.Physics != null)
                    puppet.Physics.Enabled = false;
                MyEntities.Add(puppet);
                pilot.Standing = true;
                pilot.StoodSinceMs = nowMs;
                Interlocked.Increment(ref m_pilotsStood);
                return false;
            case GhostSeatPlan.Step.Attach:
                if (pilot.Standing && clientsHaveGrid && !clientsHavePuppet)
                    Interlocked.Increment(ref m_pilotAttachTimeouts);
                Attach(pilot, cockpit);
                return false;
            default:
                if (pilot.Standing && cockpit != null)
                {
                    // Until it sits it stands at the seat, wherever the ghost is this frame.
                    MatrixD at = cockpit.WorldMatrix;
                    puppet.PositionComp.SetWorldMatrix(ref at);
                }
                return false;
        }
    }

    /// <summary>The seat's block on this node while it works and is part of a ghost grid. One shot below its working
    /// state holds nobody, on any node. A unit's ghost keeps the source's
    /// entity ids, so the block is found by its id.</summary>
    private static MyCockpit SeatOf(Seat seat) =>
        MyEntities.GetEntityById(seat.Block)
            is MyCockpit
            {
                MarkedForClose: false,
                IsFunctional: true,
                CubeGrid.MarkedForClose: false
            } cockpit
        && GhostGrids.IsGhost(cockpit.CubeGrid)
            ? cockpit
            : null;

    /// <summary>Whether a client has the grid, and whether every client that has it has the puppet as well.</summary>
    private static void Clients(
        MyCubeGrid grid,
        MyCharacter puppet,
        out bool haveGrid,
        out bool havePuppet
    )
    {
        haveGrid = false;
        havePuppet = true;
        if (
            MyMultiplayer.GetReplicationServer() is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(grid) is not IMyReplicable gridReplicable
        )
            return;
        IMyReplicable puppetReplicable = MyExternalReplicable.FindByObject(puppet);
        foreach (var client in server.m_clientStates.Values)
        {
            if (!client.Replicables.ContainsKey(gridReplicable))
                continue;
            haveGrid = true;
            if (
                puppetReplicable == null
                || !client.Replicables.TryGetValue(puppetReplicable, out var data)
                || data.IsPending
            )
                havePuppet = false;
        }
    }

    private static void Fetch(SeatPilot pilot, long nowMs)
    {
        pilot.Fetching = true;
        // A character that just left its node answers with an error: asked again a second later.
        pilot.NextFetchMs = nowMs + 1000;
        Seat seat = pilot.Seat;
        Task.Run(() =>
        {
            byte[] builder = null;
            try
            {
                builder = FetchBuilder(seat.Node, seat.Character);
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref m_pilotFetchErrors);
                LogPilotError("no builder of pilot " + seat.Character + ": " + exception.Message);
            }
            ClusterControlServer.Invoke(() =>
            {
                pilot.Builder = builder;
                pilot.Fetching = false;
                return true;
            });
        });
    }

    /// <summary>Game thread: the puppet entity, out of the scene. Like an on-foot ghost it has an id of its own,
    /// carries nothing, belongs to no player's session and is never saved.</summary>
    private static bool BuildPuppet(SeatPilot pilot, MyCockpit cockpit)
    {
        using MemoryStream stream = new MemoryStream(pilot.Builder, writable: false);
        if (
            !MyObjectBuilderSerializerKeen.DeserializeXML(
                stream,
                out MyObjectBuilder_Character builder
            )
        )
        {
            pilot.Builder = null;
            Interlocked.Increment(ref m_pilotFetchErrors);
            return false;
        }
        builder.EntityId = MyEntityIdentifier.AllocateId();
        builder.Name = null;
        builder.HandWeapon = null;
        builder.Inventory = null;
        builder.IsPersistenceCharacter = false;
        // As its node sent it, it sits. A client that gets it before it is attached must see it standing.
        builder.MovementState = MyCharacterMovementEnum.Standing;
        builder.PositionAndOrientation = new MyPositionAndOrientation(cockpit.WorldMatrix);
        builder.LinearVelocity = default;
        if (MyEntities.CreateFromObjectBuilder(builder, fadeIn: false) is not MyCharacter entity)
        {
            pilot.Builder = null;
            Interlocked.Increment(ref m_pilotAttachFailures);
            return false;
        }
        entity.Save = false;
        // What the clients animate it from while it stands; one that sits takes no state.
        entity.GetNetState(out MyCharacterClientState state);
        Ghost ghost = new Ghost
        {
            Source = pilot.Seat.Character,
            Node = pilot.Seat.Node,
            Entity = entity,
            Identity = pilot.Seat.Identity,
            SeenMs = Environment.TickCount64,
            Last = new Sample(
                pilot.Seat.Character,
                0,
                SampleFlags.InSeat,
                cockpit.WorldMatrix.Translation,
                Quaternion.CreateFromRotationMatrix(cockpit.WorldMatrix),
                Vector3.Zero,
                state,
                "",
                pilot.Seat.Identity,
                pilot.Seat.Grid,
                pilot.Seat.Block
            ),
        };
        // Known as a ghost character before it is in the scene: no update list takes it, and damage to it is the
        // simulating node's to apply.
        ByEntity[entity.EntityId] = ghost;
        Interlocked.Increment(ref m_count);
        Interlocked.Increment(ref m_pilotCount);
        pilot.Puppet = ghost;
        // From now on, seated or still standing: every way a ghost's grid closes takes the puppet with it.
        IMyEntity grid = cockpit.CubeGrid;
        grid.OnMarkForClose -= OnSeatGridClosing;
        grid.OnMarkForClose += OnSeatGridClosing;
        Interlocked.Increment(ref m_pilotsBuilt);
        return true;
    }

    private static void Attach(SeatPilot pilot, MyCockpit cockpit)
    {
        MyCharacter puppet = pilot.Puppet.Entity;
        // The player entered this cockpit on its own node, where the scripts were told.
        DoubleKeyPlayerEvent entered = MyVisualScriptLogicProvider.PlayerEnteredCockpit;
        MyVisualScriptLogicProvider.PlayerEnteredCockpit = null;
        try
        {
            // calledFromInit: no control is handed over, no sound, and the seat is not put into the update lists.
            cockpit.AttachPilot(
                puppet,
                cockpit.m_sitAnimation,
                storeOriginalPilotWorld: false,
                calledFromInit: true
            );
        }
        finally
        {
            MyVisualScriptLogicProvider.PlayerEnteredCockpit = entered;
        }
        pilot.Standing = false;
        if (cockpit.Pilot != puppet)
        {
            Interlocked.Increment(ref m_pilotAttachFailures);
            ClosePuppet(pilot);
            pilot.NextFetchMs = Environment.TickCount64 + 1000;
            pilot.Builder = null;
            return;
        }
        pilot.Cockpit = cockpit;
    }

    /// <summary>Game thread: a grid entity is about to close, before its blocks do. A cockpit that closes with a
    /// pilot puts the pilot into the world (<c>MyCockpit.Closing</c>): the puppets of the grid go first.</summary>
    private static void OnSeatGridClosing(IMyEntity grid) => ClearSeats(new[] { (MyEntity)grid });

    /// <summary>
    /// Game thread: the puppets of these ghost grids close now, seated or about to be. When it returns the seats are
    /// empty, so the caller can seat the real pilots in the same entities in the same frame. Called before a ghost
    /// becomes the simulated grid in place. No new puppet comes until a ghost shows the seat again.
    /// </summary>
    internal static void ClearSeats(IEnumerable<MyEntity> grids)
    {
        if (!AnyPilot)
            return;
        HashSet<long> closing = grids.Select(grid => grid.EntityId).ToHashSet();
        foreach (SeatPilot pilot in Pilots.Values)
            if (closing.Contains(pilot.Seat.Grid))
                ClosePuppet(pilot);
    }

    /// <summary>Game thread (<c>MyCockpit.OnUnregisteredFromGridSystems</c> prefix): a seat's block is being removed
    /// from its grid. The game would eject the puppet and kill it with 1000 Destruction, which the damage relay would
    /// pass on to the body. The body's own node does that when its own block goes. Also instead of
    /// <c>MyCockpit.RemovePilot</c> for a puppet. True when the seat had one.</summary>
    internal static bool ClearSeat(MyCockpit cockpit)
    {
        if (!AnyPilot || cockpit.m_pilot is not { } sitting || !IsPilot(sitting))
            return false;
        foreach (SeatPilot pilot in Pilots.Values)
            if (pilot.Puppet?.Entity == sitting)
            {
                ClosePuppet(pilot);
                return true;
            }
        return false;
    }

    /// <summary>Game thread: the puppet closes, which empties its seat by the cockpit's own handler
    /// (<c>m_pilot_OnMarkForClose</c>) and takes it from the clients with its replicable.</summary>
    private static void ClosePuppet(SeatPilot pilot)
    {
        if (pilot.Puppet is not { } ghost)
            return;
        MyCockpit cockpit = pilot.Cockpit;
        MyCharacter puppet = ghost.Entity;
        pilot.Puppet = null;
        pilot.Cockpit = null;
        pilot.Standing = false;
        if (cockpit is { Closed: false })
        {
            // What MyCockpit.RemovePilot takes back and the close handler does not. The grid may live on as the
            // simulated one. The handler left on the identity is GroupPoolScrubber's to remove.
            MyCubeGrid grid = cockpit.CubeGrid;
            grid.UnregisterOccupiedBlock(cockpit);
            grid.GridSystems?.RadioSystem?.Unregister(puppet.RadioBroadcaster);
            grid.GridSystems?.RadioSystem?.Unregister(puppet.RadioReceiver);
        }
        if (!puppet.MarkedForClose)
            ClusterCloseScope.Run(() => puppet.Close());
        if (ByEntity.TryRemove(puppet.EntityId, out _))
            Interlocked.Decrement(ref m_count);
        Interlocked.Decrement(ref m_pilotCount);
        Interlocked.Increment(ref m_pilotsClosed);
    }

    /// <summary>Any thread: the entity is a puppet in a ghost's seat.</summary>
    internal static bool IsPilot(MyEntity entity) =>
        AnyPilot
        && entity != null
        && ByEntity.TryGetValue(entity.EntityId, out Ghost ghost)
        && ghost.Last.Is(SampleFlags.InSeat);

    /// <summary>Game thread: the seats and their counters, for GET /cluster/ghost-characters.</summary>
    private static object PilotStatus() =>
        new
        {
            enabled = PilotsEnabled,
            seats = Pilots
                .Values.Select(pilot => new
                {
                    character = pilot.Seat.Character,
                    source = pilot.Seat.Node,
                    identity = pilot.Seat.Identity,
                    grid = pilot.Seat.Grid,
                    block = pilot.Seat.Block,
                    entity = pilot.Puppet?.Entity.EntityId ?? 0,
                    seated = pilot.Cockpit != null,
                    standing = pilot.Standing,
                    builder = pilot.Builder != null,
                    seatShown = SeatOf(pilot.Seat) != null,
                    bodyHere = MyEntities.EntityExists(pilot.Seat.Character),
                })
                .ToArray(),
            built = Interlocked.Read(ref m_pilotsBuilt),
            closed = Interlocked.Read(ref m_pilotsClosed),
            stood = Interlocked.Read(ref m_pilotsStood),
            attachTimeouts = Interlocked.Read(ref m_pilotAttachTimeouts),
            attachFailures = Interlocked.Read(ref m_pilotAttachFailures),
            fetchErrors = Interlocked.Read(ref m_pilotFetchErrors),
            errors = Interlocked.Read(ref m_pilotErrors),
        };
}
