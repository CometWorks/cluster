using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using PluginSdk.Storage;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2446: a node the Registry declared Dead behind a cut region link gets its storage connection back before
    /// its heartbeat brings the 409. The shared store tells the service which node epoch it is, and it closes for
    /// good at the first refused write or when the node is fenced. A stand-in service on loopback counts what
    /// reaches the wire; the node's own shared store is not touched.
    /// </summary>
    private static void StorageFence()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("storage-fence: " + message);
        }
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int writes = 0;
        int identified = 0;
        string who = null;
        bool dead = false;

        void Serve(TcpClient connection)
        {
            try
            {
                using NetworkStream stream = connection.GetStream();
                var head = new byte[9];
                while (true)
                {
                    stream.ReadExactly(head, 0, 9);
                    var body = new byte[BitConverter.ToInt32(head, 0) - 5];
                    stream.ReadExactly(body, 0, body.Length);
                    byte status = 0;
                    byte[] answer = Array.Empty<byte>();
                    if (head[4] == 14) // Identify: node id, registry epoch
                    {
                        int length = BitConverter.ToUInt16(body, 0);
                        Volatile.Write(
                            ref who,
                            Encoding.UTF8.GetString(body, 2, length)
                                + "/"
                                + BitConverter.ToUInt64(body, 2 + length)
                        );
                        Interlocked.Increment(ref identified);
                    }
                    else if (head[4] == 12) // Batch: every write of the SDK is one
                    {
                        Interlocked.Increment(ref writes);
                        if (Volatile.Read(ref dead))
                            status = 9; // Fenced
                        else
                            answer = new byte[16];
                    }
                    var reply = new byte[10 + answer.Length];
                    BitConverter.GetBytes(6 + answer.Length).CopyTo(reply, 0);
                    reply[4] = 0x80;
                    Buffer.BlockCopy(head, 5, reply, 5, 4);
                    reply[9] = status;
                    answer.CopyTo(reply, 10);
                    stream.Write(reply, 0, reply.Length);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    TcpClient connection = listener.AcceptTcpClient();
                    new Thread(() => Serve(connection)) { IsBackground = true }.Start();
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        })
        {
            IsBackground = true,
        }.Start();

        StoreResult Write(StorageClient store) =>
            store
                .BatchAsync(
                    new[]
                    {
                        StoreOp.Put("plugins/x/Homes/1.xml", new byte[] { 1 }, StoreCondition.Any),
                    },
                    default
                )
                .GetAwaiter()
                .GetResult();
        StorageClient Connect(string name)
        {
            var store = new StorageClient("127.0.0.1", port, "", name, _ => { });
            DateTime until = DateTime.UtcNow.AddSeconds(10);
            while (!store.IsConnected && DateTime.UtcNow < until)
                Thread.Sleep(20);
            Check(store.IsConnected, name + " did not connect to the stand-in service");
            return store;
        }

        var node = Connect("self-test node");
        var rejected = Connect("self-test rejected");
        try
        {
            // The node registers after its store connected: both connections say who they are.
            node.IdentifyAs("node-7", 42);
            DateTime until = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref identified) < 2 && DateTime.UtcNow < until)
                Thread.Sleep(20);
            Check(
                Volatile.Read(ref identified) == 2 && Volatile.Read(ref who) == "node-7/42",
                $"the service was told {Volatile.Read(ref who)} on {identified} connection(s), expected node-7/42 on 2"
            );
            Check(Write(node).Code == StoreCode.Ok, "a member's write failed");

            // The Registry declared this epoch dead; the node has not heard its 409 yet.
            Volatile.Write(ref dead, true);
            StoreResult refused = Write(node);
            Check(
                refused.Code == StoreCode.Unavailable
                    && refused.Detail == StorageClient.FencedDetail,
                $"a refused write answered {refused.Code} \"{refused.Detail}\""
            );
            Check(node.IsFenced, "the store stayed open after the service refused a write");
            int reached = Volatile.Read(ref writes);
            StoreResult again = Write(node);
            StoreResult read = node.GetAsync("plugins/x/Homes/1.xml", null, default)
                .GetAwaiter()
                .GetResult();
            Check(
                again.Code == StoreCode.Unavailable
                    && read.Code == StoreCode.Unavailable
                    && Volatile.Read(ref writes) == reached,
                $"after the refusal: write {again.Code}, read {read.Code}, {Volatile.Read(ref writes) - reached} more write(s) on the wire"
            );

            // The other way round: the node hears its 409 first (FenceForRejection). Nothing more leaves it.
            rejected.Fence("self-test");
            StoreResult late = Write(rejected);
            Check(
                late.Code == StoreCode.Unavailable
                    && late.Detail == StorageClient.FencedDetail
                    && Volatile.Read(ref writes) == reached,
                $"a fenced node's write answered {late.Code} and {Volatile.Read(ref writes) - reached} reached the service"
            );
            Console.WriteLine(
                $"[ClusterPlugin] storage-fence: identified as {who}, {reached} write(s) reached the service, none after the fence"
            );
        }
        finally
        {
            node.Dispose();
            rejected.Dispose();
            listener.Stop();
        }
    }
}
