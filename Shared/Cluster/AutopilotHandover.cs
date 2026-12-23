using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PluginSdk.Clustering;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Screens.Helpers;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3050: what the autopilots of a grid (AI Flight, Remote Control) keep out of their object builders, carried to the
/// node that takes the grid over:
///
/// - The waypoint flown to while a detour is on. Around an obstacle, or while climbing, the current waypoint is not one
///   of the route's, vanilla saves index -1, and the loaded autopilot starts the route again.
/// - The direction of a patrol: a loaded one always flies forward, so a ship on its way back turned around.
/// - The start of the leg, which the course correction steers along.
/// - A connector or landing gear action of the reached waypoint, which vanilla runs one second later.
///
/// The AI Basic and Recorder blocks push their route again when they start working on the target; the waypoint set
/// here is then kept by MyAutopilotComponentPatch (T-0170). <c>flip.autopilotState</c>=false turns it off.
/// </summary>
internal static class AutopilotHandover
{
    private const string HandoverKey = "cluster.autopilot";
    private const byte Version = 1;
    private static IDisposable s_registration;

    public static void Install()
    {
        s_registration?.Dispose();
        s_registration = PluginHandoverService.Register(HandoverKey, new Handler());
    }

    private static IEnumerable<(MyTerminalBlock Block, MyAutopilotComponent Pilot)> Pilots(
        long gridId
    )
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            yield break;
        foreach (MyTerminalBlock block in grid.GetFatBlocks<MyTerminalBlock>())
            if (block.Components.TryGet(out MyAutopilotComponent pilot))
                yield return (block, pilot);
    }

    private sealed class Handler : IPluginGridHandover
    {
        /// <summary>The state of a grid that stopped here, for the case that it goes on here (<see cref="Stayed"/>).</summary>
        private readonly Dictionary<long, byte[]> stopped = new Dictionary<long, byte[]>();

        public byte[] Leaving(long gridId)
        {
            if (!ClusterConfig.GetBool("flip.autopilotState"))
                return null;
            var result = new MemoryStream();
            var writer = new BinaryWriter(result, Encoding.UTF8);
            writer.Write(Version);
            int count = 0;
            foreach ((MyTerminalBlock block, MyAutopilotComponent pilot) in Pilots(gridId))
            {
                List<MyAutopilotWaypoint> route = pilot.Waypoints;
                if (!pilot.AutoPilotEnabled || route == null || route.Count == 0)
                    continue;
                MyAutopilotWaypoint current = pilot.CurrentWaypoint;
                int index = route.IndexOf(current);
                if (index < 0)
                    index = route.IndexOf(pilot.m_destinationWaypoint);
                writer.Write(block.EntityId);
                writer.Write(route.Count);
                writer.Write(index);
                writer.Write(pilot.m_patrolDirectionForward);
                // A detour's own start says nothing about the leg.
                writer.Write(index >= 0 && route[index] == current);
                writer.Write(pilot.m_travelStartPosition.X);
                writer.Write(pilot.m_travelStartPosition.Y);
                writer.Write(pilot.m_travelStartPosition.Z);
                writer.Write(pilot.m_isCenteredOnPath);
                byte[] action = Action(pilot);
                writer.Write(action.Length);
                writer.Write(action);
                count++;
            }
            byte[] state = count == 0 ? null : result.ToArray();
            if (state == null)
                stopped.Remove(gridId);
            else
                stopped[gridId] = state;
            return state;
        }

        public void Left(long gridId) => stopped.Remove(gridId);

        /// <summary>The grid may have been built again here.</summary>
        public void Stayed(long gridId)
        {
            if (stopped.Remove(gridId, out byte[] state))
                Apply(gridId, state);
        }

        public void Arrived(long gridId, byte[] state)
        {
            stopped.Remove(gridId);
            if (state?.Length > 0)
                Apply(gridId, state);
        }
    }

    private static byte[] Action(MyAutopilotComponent pilot)
    {
        if (pilot.m_delayedAction?.GetObjectBuilder() is not { } builder)
            return Array.Empty<byte>();
        var stream = new MemoryStream();
        return MyObjectBuilderSerializerKeen.SerializePB(stream, builder)
            ? stream.ToArray()
            : Array.Empty<byte>();
    }

    private static void Apply(long gridId, byte[] state)
    {
        using var reader = new BinaryReader(new MemoryStream(state), Encoding.UTF8);
        if (reader.ReadByte() != Version)
            return;
        Dictionary<long, MyAutopilotComponent> pilots = Pilots(gridId)
            .ToDictionary(item => item.Block.EntityId, item => item.Pilot);
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            long block = reader.ReadInt64();
            int count = reader.ReadInt32();
            int index = reader.ReadInt32();
            bool forward = reader.ReadBoolean();
            bool onLeg = reader.ReadBoolean();
            var start = new Vector3D(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            bool centered = reader.ReadBoolean();
            byte[] action = reader.ReadBytes(reader.ReadInt32());
            if (!pilots.TryGetValue(block, out MyAutopilotComponent pilot))
                continue;
            pilot.m_patrolDirectionForward = forward;
            // The route itself came with the block. Another length: something already changed it here.
            if (index >= 0 && pilot.Waypoints?.Count == count)
            {
                if (pilot.CurrentWaypoint != pilot.Waypoints[index])
                    pilot.CurrentWaypoint = pilot.Waypoints[index];
                if (onLeg)
                {
                    pilot.m_travelStartPosition = start;
                    pilot.m_isCenteredOnPath = centered;
                }
            }
            if (
                action.Length > 0
                && MyObjectBuilderSerializerKeen.DeserializePB(
                    new MemoryStream(action),
                    out MyObjectBuilder_ToolbarItem builder
                )
                && MyToolbarItemFactory.CreateToolbarItem(builder) is MyToolbarItemActions item
            )
            {
                pilot.m_delayedAction = item;
                pilot.m_activationTimeForDelayedAction = DateTime.UtcNow;
            }
        }
    }
}
