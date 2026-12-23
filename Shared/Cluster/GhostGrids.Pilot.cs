using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Library.Collections;
using VRage.ModAPI;
using VRage.Network;
using VRage.ObjectBuilders.Private;
using VRage.Serialization;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3033: a unit with a pilot aboard starts in the entity its ghost had (<see cref="StartInPlace"/>), so a client of
/// the target keeps the ship at the takeover. Built again, the ship was missing there for 0.9 to 1.6 s.
///
/// The kept seat gets what <c>MyCockpit.Init</c> gives a seat built with its pilot: the body, made from the seat's
/// builder, waits in the seat and the game attaches it before the next frame. Control, the client's follow and the
/// reports then go as after a build.
///
/// The clients need more. The game sends a seated body as the ids of the seat and the body, because it expects the
/// client to have built both with the grid. A client that has the grid already has no such body, so it would show an
/// empty seat for as long as it sees the ship. Those clients get the body's full builder once
/// (<see cref="SaveSeatedBody"/>), and are told again who sits in the seat (<see cref="RepeatSeat"/>).
/// </summary>
internal static partial class GhostGrids
{
    /// <summary><c>flip.startWithPilotInPlace</c>: off, a unit with a pilot aboard is built again.</summary>
    private static bool PilotInPlace => ClusterConfig.GetBool("flip.startWithPilotInPlace");

    /// <summary>How long a client may take to ask for the body before the entry is dropped.</summary>
    private const long SeatedForMs = 60_000;

    /// <summary>Frames after the start at which the clients are told again who sits in the seat. A client that gets
    /// the body later than this tries by itself every 100 frames.</summary>
    private static readonly int[] RepeatSeatFrames = [10, 20, 40, 80];

    /// <summary>Game thread: per body seated in a kept grid, the clients that had the grid and not the body.</summary>
    private static readonly Dictionary<long, (HashSet<Endpoint> Clients, long UntilMs)> SeatedKept =
        new();
    private static long m_keptPilots;
    private static long m_keptPilotBodiesSent;

    /// <summary>
    /// Game thread, before a start in place changes anything: makes the bodies of the pilots in
    /// <paramref name="builders"/>. Null when each can take its seat in the kept entity, else why the unit is built
    /// again, with no body left behind.
    /// </summary>
    private static string MakePilots(
        List<Ghost> ghosts,
        MyObjectBuilder_CubeGrid[] builders,
        List<(MyCockpit Seat, MyObjectBuilder_Cockpit Builder, MyCharacter Body)> pilots
    )
    {
        List<(MyCockpit Seat, MyObjectBuilder_Cockpit Builder)> seats = new();
        for (int i = 0; i < builders.Length; i++)
            foreach (
                MyObjectBuilder_Cockpit builder in builders[i]
                    .CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
                    .Where(block => block.Pilot != null)
            )
            {
                if (!PilotInPlace)
                    return "pilot";
                if (
                    MyEntities.GetEntityById(builder.EntityId)
                        is not MyCockpit { MarkedForClose: false } seat
                    || seat.CubeGrid != ghosts[i].Entity
                )
                    return "pilot: no seat";
                // A body this node simulated before and did not let go of yet. Its state is older than the builder's.
                if (seat.Pilot is { Save: true } || MyEntities.EntityExists(builder.Pilot.EntityId))
                    return "pilot: a body is here";
                seats.Add((seat, builder));
            }
        foreach ((MyCockpit seat, MyObjectBuilder_Cockpit builder) in seats)
        {
            MyCharacter body = null;
            try
            {
                body =
                    MyEntities.CreateFromObjectBuilder(builder.Pilot, fadeIn: false) as MyCharacter;
            }
            catch (Exception exception)
            {
                Log("pilot " + builder.Pilot.EntityId + " can't be made: " + exception);
            }
            if (body == null)
            {
                foreach (var made in pilots)
                    ClusterCloseScope.Run(() => made.Body.Close());
                pilots.Clear();
                return "pilot: no body";
            }
            pilots.Add((seat, builder, body));
        }
        return null;
    }

    /// <summary>Game thread, after the kept grids are simulated again: what <c>MyCockpit.Init</c> does for a seat built
    /// with a pilot. The game attaches the body in the seat's update before the next frame.</summary>
    private static void SeatPilots(
        List<(MyCockpit Seat, MyObjectBuilder_Cockpit Builder, MyCharacter Body)> pilots
    )
    {
        foreach ((MyCockpit seat, MyObjectBuilder_Cockpit builder, MyCharacter body) in pilots)
        {
            seat.m_sitAnimation = builder.SitAnimation;
            seat.m_pilotJetpackEnabledBackup = builder.PilotJetpackEnabled;
            seat.m_singleWeaponMode = builder.UseSingleWeaponMode;
            seat.IsInFirstPersonView = builder.IsInFirstPersonView;
            seat.m_pilotGunDefinition = builder.PilotGunDefinition;
            seat.m_pilotRelativeWorld = builder.PilotRelativeWorld is MyPositionAndOrientation at
                ? (Matrix)at.GetMatrix()
                : null;
            if (
                seat is MyCryoChamber cryo
                && builder
                    is MyObjectBuilder_CryoChamber { SteamId: ulong steam, SerialId: int serial }
            )
                cryo.m_currentPlayerId = new MyPlayer.PlayerId(steam, serial);
            seat.m_savedPilot = body;
            seat.m_defferAttach = true;
            seat.RegisterForUpdates();
            seat.NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
            NoteViewers(seat.CubeGrid, body.EntityId);
            Interlocked.Increment(ref m_keptPilots);
        }
    }

    /// <summary>Game thread: the clients that have the grid now have it with an empty seat.</summary>
    private static void NoteViewers(MyCubeGrid grid, long body)
    {
        long nowMs = Environment.TickCount64;
        foreach (
            long old in SeatedKept.Where(x => x.Value.UntilMs < nowMs).Select(x => x.Key).ToList()
        )
            SeatedKept.Remove(old);
        if (
            MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(grid) is not IMyReplicable replicable
        )
            return;
        HashSet<Endpoint> clients = server
            .m_clientStates.Where(client => client.Value.HasReplicable(replicable))
            .Select(client => client.Key)
            .ToHashSet();
        if (clients.Count == 0)
            return;
        SeatedKept[body] = (clients, nowMs + SeatedForMs);
        foreach (int frames in RepeatSeatFrames)
            ClusterControlServer.AfterFrames(frames, () => RepeatSeat(body));
    }

    /// <summary>Game thread: tells the clients who sits in the seat, as the game did when the body was attached. A
    /// client that got the body since seats it, one that has it seated does nothing.</summary>
    private static void RepeatSeat(long body)
    {
        if (
            MyEntities.GetEntityById(body) is MyCharacter { MarkedForClose: false } pilot
            && pilot.Parent is MyCockpit { MarkedForClose: false } seat
            && seat.Pilot == pilot
        )
            MyMultiplayer.RaiseEvent(
                seat,
                (MyCockpit x) => x.NotifyClientPilotChanged,
                body,
                seat.m_pilotRelativeWorld,
                seat.m_sitAnimation
            );
    }

    /// <summary>
    /// Game thread, <c>MyCharacterReplicable.OnSave</c> for one client: writes the body as one outside a seat, with its
    /// builder, when it was seated in a grid the client had already. False: the game's own form is right.
    /// </summary>
    internal static bool SaveSeatedBody(
        MyCharacterReplicable replicable,
        BitStream stream,
        Endpoint client
    )
    {
        if (
            SeatedKept.Count == 0
            || replicable.Instance is not { } body
            || !SeatedKept.TryGetValue(body.EntityId, out var entry)
            || !entry.Clients.Remove(client)
        )
            return false;
        if (body.UsingEntity is not MyShipController)
            return false;
        MyObjectBuilder_Character builder;
        using (MyReplicationLayer.StartSerializingReplicable(replicable, client))
            builder = (MyObjectBuilder_Character)body.GetObjectBuilder();
        // The client gets it before it is told to seat it.
        builder.MovementState = MyCharacterMovementEnum.Standing;
        stream.WriteBool(false);
        MySerializer.Write(stream, ref builder, MyObjectBuilderSerializerKeen.Dynamic);
        Interlocked.Increment(ref m_keptPilotBodiesSent);
        return true;
    }

    /// <summary>
    /// What a shadow leaves out of its source's state: its seats are empty, so who sits there and how is no change to
    /// its entity. The state the shadow holds keeps it, and the start seats the pilot from there.
    /// </summary>
    internal static void IgnorePilots(MyObjectBuilder_CubeGrid builder)
    {
        EmptySeats(builder);
        foreach (
            MyObjectBuilder_Cockpit seat in builder.CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
        )
        {
            seat.PilotRelativeWorld = null;
            seat.PilotGunDefinition = null;
            seat.PilotJetpackEnabled = null;
            seat.IsInFirstPersonView = false;
        }
    }
}
