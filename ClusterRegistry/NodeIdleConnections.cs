using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <summary>
    /// SE-3136: how long a control connection to a node may lie idle before the Gateway closes it. The node's HttpListener
    /// does so after 15 s, and to a node in another region a request was already on its way then: it failed, and with it
    /// the change of a player's node. .NET repeats such a request only when it has no content. The pool looks every
    /// quarter of this time, so a connection is gone after about 12.5 s.
    /// </summary>
    internal static readonly TimeSpan NodeIdleTimeout = TimeSpan.FromSeconds(10);

    internal static SocketsHttpHandler NodeConnections(TimeSpan idle) =>
        new() { PooledConnectionIdleTimeout = idle };
}

internal static partial class SelfTest
{
    /// <summary>SE-3136: a node that closes a connection after 2.5 s without a request, as the Gateway meets it when the
    /// close is still on its way: the request is sent, and nothing but the end of the connection comes back.</summary>
    private static void TestNodeIdleConnections()
    {
        Assert(
            DirectGateway.NodeIdleTimeout * 1.25
                < TimeSpan.FromSeconds(15) - TimeSpan.FromSeconds(1)
        );
        using var node = new TcpListener(IPAddress.Loopback, 0);
        node.Start();
        _ = Task.Run(async () =>
        {
            while (true)
                _ = Answer(await node.AcceptTcpClientAsync());
        });
        static async Task Answer(TcpClient connection)
        {
            using (connection)
            {
                NetworkStream stream = connection.GetStream();
                var buffer = new byte[4096];
                long last = Environment.TickCount64;
                while (await stream.ReadAsync(buffer) > 0 && Environment.TickCount64 - last < 2500)
                {
                    await stream.WriteAsync(
                        "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray()
                    );
                    last = Environment.TickCount64;
                }
            }
        }
        string url = $"http://127.0.0.1:{((IPEndPoint)node.LocalEndpoint).Port}/";
        async Task<string> TwoRequests(TimeSpan idle)
        {
            using var http = new HttpClient(DirectGateway.NodeConnections(idle));
            for (int i = 0; i < 2; i++)
            {
                if (i != 0)
                    await Task.Delay(3000);
                try
                {
                    using HttpResponseMessage answer = await http.PostAsync(
                        url,
                        new StringContent("", Encoding.UTF8, "application/json")
                    );
                    Assert(answer.StatusCode == HttpStatusCode.OK);
                }
                catch (HttpRequestException)
                {
                    return "failed " + i;
                }
            }
            return "ok";
        }
        string[] results = Task.WhenAll(
                TwoRequests(TimeSpan.FromMinutes(1)),
                TwoRequests(TimeSpan.FromSeconds(1))
            )
            .GetAwaiter()
            .GetResult();
        if (results is not ["failed 1", "ok"])
            throw new InvalidOperationException(
                "node-idle-connections: " + string.Join(", ", results)
            );
    }
}
