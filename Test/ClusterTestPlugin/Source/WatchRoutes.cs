using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage.Network;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3498: <c>GET /watch-view?client=</c>, the grids and characters in the client's view on this node, whether
/// the node still waits for the client to have them, and who sits where.
/// Test/watch_view.py compares it with what the client has.</summary>
internal static class WatchRoutes
{
    public static void Register() =>
        TestRoutes.Add(
            "GET",
            "/watch-view",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => View(client)));
            }
        );

    private static object View(ulong id)
    {
        var server = (MyReplicationServer)MyMultiplayer.Static.ReplicationLayer;
        MyClient client =
            server.m_clientStates.Values.FirstOrDefault(c => c.State.EndpointId.Id.Value == id)
            ?? throw new InvalidOperationException("Client " + id + " is not on this node");
        List<IMyReplicable> sent = client.Replicables.Keys.ToList();
        bool Waits(IMyReplicable one) =>
            client.Replicables[one] is { IsPending: true } or { IsStreaming: true };
        return new
        {
            grids = sent.OfType<MyCubeGridReplicable>()
                .Where(one => one.Instance is { MarkedForClose: false })
                .Select(one => (Grid: one.Instance, Waits: Waits(one)))
                .ToDictionary(
                    one => one.Grid.EntityId.ToString(),
                    one => new
                    {
                        waits = one.Waits,
                        name = one.Grid.DisplayName,
                        blocks = one.Grid.BlocksCount,
                        at = At(one.Grid.PositionComp.GetPosition()),
                        seats = one
                            .Grid.GetFatBlocks<MyCockpit>()
                            .Where(seat => seat.Pilot != null)
                            .ToDictionary(
                                seat => seat.EntityId.ToString(),
                                seat => seat.Pilot.EntityId
                            ),
                    }
                ),
            characters = sent.OfType<MyCharacterReplicable>()
                .Where(one => one.Instance is { MarkedForClose: false })
                .Select(one => (Body: one.Instance, Waits: Waits(one)))
                .ToDictionary(
                    one => one.Body.EntityId.ToString(),
                    one => new
                    {
                        waits = one.Waits,
                        at = At(one.Body.PositionComp.GetPosition()),
                        seat = (one.Body.Parent as MyCockpit)?.EntityId ?? 0,
                    }
                ),
        };
    }

    private static double[] At(Vector3D at) => new[] { at.X, at.Y, at.Z };
}
