using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Networking;
using Sandbox.Game.Replication;
using VRage;
using VRage.Collections;
using VRage.Library.Collections;
using VRage.Network;
using VRage.Replication;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>Takes down what a replication layer sends.</summary>
    public class SentMessages : DispatchProxy
    {
        public readonly List<(string What, BitStream Data)> Sent = new();

        protected override object Invoke(MethodInfo method, object[] args)
        {
            if (method.Name == "GetBitStreamPacketData")
                return MyNetworkWriter.GetBitStreamPacketData();
            if (method.Name.StartsWith("Send") && args[0] is MyPacketDataBitStreamBase packet)
            {
                var data = new BitStream();
                data.ResetRead(packet.Stream.DataPointer, packet.Stream.BitPosition, true);
                Sent.Add((method.Name, data));
            }
            return method.ReturnType.IsValueType && method.ReturnType != typeof(void)
                ? System.Activator.CreateInstance(method.ReturnType)
                : null;
        }
    }

    private sealed class SentPacket : MyPacket
    {
        public override void Return() { }
    }

    /// <summary>
    /// SE-3137: the game's own client layer holds a leftover component under the id of the one that this node sends next.
    /// The message before it takes the leftover away, and does nothing on a client without one.
    /// </summary>
    private static void LeftoverComponents()
    {
        var player = new Endpoint(76561199500022280UL, 0);
        var toClient = DispatchProxy.Create<IReplicationServerCallback, SentMessages>();
        List<(string What, BitStream Data)> sent = ((SentMessages)(object)toClient).Sent;
        var server = new MyReplicationServer(toClient, new EndpointId(1), Thread.CurrentThread);
        var client = new MyReplicationClient(
            player,
            DispatchProxy.Create<IReplicationClientCallback, SentMessages>(),
            (MyClientStateBase)
                AccessTools.CreateInstance(
                    AccessTools.TypeByName("SpaceEngineers.Game.Multiplayer.MySpaceClientState")
                ),
            1 / 60f,
            null,
            false,
            Thread.CurrentThread
        );
        static MyClient NewClient()
        {
            var one = (MyClient)
                System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                    typeof(MyClient)
                );
            AccessTools
                .Field(typeof(MyClient), "State")
                .SetValue(
                    one,
                    AccessTools.CreateInstance(
                        AccessTools.TypeByName("SpaceEngineers.Game.Multiplayer.MySpaceClientState")
                    )
                );
            return one;
        }
        var id = new NetworkId(StableNetworkIds.IdOf(12345));
        var part = new MyEventProxyEntityComponentReplicable();
        server.AddNetworkObject(id, part);

        var leftover = new MyEventProxyEntityComponentReplicable();
        client.AddNetworkObject(id, leftover);
        var next = new MyEventProxyEntityComponentReplicable();
        client.AddNetworkObject(id, next);
        Assert(
            client.GetObjectByNetworkId(id) == leftover,
            "without a removal the client keeps the leftover"
        );

        MyClient view = NewClient();
        void Announce(IMyReplicable obj) =>
            LeftoverComponentPatch.Prefix(server, obj, view, player);
        Announce(part);
        Assert(sent.Count == 0, "none for a client that logged in here and gets it the first time");
        Announce(part);
        Assert(
            sent.Count == 1 && sent[0].What == "SendReplicationDestroy",
            "one removal goes out before the component"
        );
        client.ProcessReplicationDestroy(new SentPacket { BitStream = sent[0].Data });
        Assert(client.GetObjectByNetworkId(id) == null, "the leftover is gone");
        client.AddNetworkObject(id, next);
        Assert(client.GetObjectByNetworkId(id) == next, "the new component is registered");

        // Another client came from another node: that one may have shown it the component.
        view = NewClient();
        LeftoverComponentPatch.Arrived(view.State);
        var other = new NetworkId(StableNetworkIds.IdOf(54321));
        var another = new MyEventProxyEntityComponentReplicable();
        server.AddNetworkObject(other, another);
        Announce(another);
        client.ProcessReplicationDestroy(new SentPacket { BitStream = sent[1].Data });
        client.AddNetworkObject(other, another);
        Assert(
            client.GetObjectByNetworkId(other) == another
                && client.GetObjectByNetworkId(id) == next,
            "the removal of an id the client doesn't have changes nothing"
        );

        var fromRegistry = new MyEventProxyEntityComponentReplicable();
        server.AddNetworkObject(new NetworkId(70001), fromRegistry);
        Announce(fromRegistry);
        var block = new MyTerminalReplicable();
        server.AddNetworkObject(new NetworkId(StableNetworkIds.IdOf(777)), block);
        Announce(block);
        Assert(
            sent.Count == 2,
            "one for a client that came from another node, none for an id of the Registry's, none for a block"
        );
        // SE-3142: a node's removal and its component are taken back when the client leaves before it got them. It keeps
        // the leftover, and the next node has to send the removal again.
        view = NewClient();
        LeftoverComponentPatch.Arrived(view.State);
        Announce(part);
        Assert(sent.Count == 3, "the first node's removal, which never gets to the client");
        Assert(client.GetObjectByNetworkId(id) == next, "the client still has the leftover");
        view = NewClient();
        LeftoverComponentPatch.Arrived(view.State);
        Announce(part);
        Assert(sent.Count == 4, "the next node sends the removal before the component again");
        client.ProcessReplicationDestroy(new SentPacket { BitStream = sent[3].Data });
        client.AddNetworkObject(id, part);
        Assert(client.GetObjectByNetworkId(id) == part, "and the component takes its place");
        Assert(
            LeftoverComponentPatch.Concerns(part, id.Value)
                && !LeftoverComponentPatch.Concerns(fromRegistry, 70001)
                && !LeftoverComponentPatch.Concerns(block, StableNetworkIds.IdOf(777)),
            "only removals that the next node sends again are taken back"
        );
        var piece = new MyCubeGridReplicable();
        // What the client may have had before waits until what it hangs under is confirmed.
        bool Waits(bool pending, MyClient one, IMyReplicable component)
        {
            AccessTools
                .Field(typeof(MyClient), "Replicables")
                .SetValue(one, new MyConcurrentDictionary<IMyReplicable, MyReplicableClientData>());
            one.Replicables.Add(block, new MyReplicableClientData { IsPending = pending });
            return LeftoverComponentPatch.WaitsFor(server, component, block, one);
        }
        bool BlockWaits(bool pending, MyClient one)
        {
            one.Replicables.Clear();
            one.Replicables.Add(piece, new MyReplicableClientData { IsPending = pending });
            return LeftoverComponentPatch.WaitsFor(server, block, piece, one);
        }
        MyClient fresh = NewClient();
        Assert(
            !Waits(true, fresh, part),
            "the first copy of a client that logged in here goes out"
        );
        LeftoverComponentPatch.Prefix(server, part, fresh, player);
        Assert(Waits(true, fresh, part), "the next copy waits for its block");
        Assert(!Waits(false, fresh, part), "and goes out once the block is confirmed");
        Assert(!BlockWaits(true, fresh), "so does a block that goes out with its grid");
        LeftoverComponentPatch.Prefix(server, block, fresh, player);
        Assert(
            BlockWaits(true, fresh) && !BlockWaits(false, fresh),
            "a block that broke off waits until its piece is confirmed"
        );
        Assert(
            Waits(true, view, another) && !Waits(true, view, fromRegistry),
            "any calculated id waits for a client that came from another node"
        );
        Assert(
            Harmony
                .GetPatchInfo(
                    AccessTools.Method(typeof(MyReplicationServer), "SendReplicationCreate")
                )
                ?.Prefixes.Any(one =>
                    one.PatchMethod.DeclaringType == typeof(LeftoverComponentPatch)
                ) == true,
            "the patch is applied"
        );
    }
}
