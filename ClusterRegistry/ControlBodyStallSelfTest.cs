using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ClusterProtocol;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2330 (msi bed 2026-12-05): a region link cut in the middle of an import left the target node's single control
    /// thread reading a body that never came, and every later control request queued behind it until the node was
    /// declared dead 180 s later. Here a client sends half a body and goes quiet without closing: the read must end
    /// with an IOException within two stall periods, and the listener must answer the next request.
    /// </summary>
    private static void TestControlBodyStall()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("control-body-stall: " + what);
        }
        int port;
        using (TcpListener probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        using HttpListener listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        TimeSpan stall = TimeSpan.FromMilliseconds(500);

        // A whole body is read as it is.
        Task<byte[]> whole = Task.Run(() =>
            HttpListenerBodyRead.ReadAll(listener.GetContext(), stall: stall)
        );
        using (HttpClient http = new HttpClient())
        {
            Task<HttpResponseMessage> sent = http.PostAsync(
                $"http://127.0.0.1:{port}/import",
                new ByteArrayContent(new byte[200_000])
            );
            Check(whole.Wait(TimeSpan.FromSeconds(10)), "a whole body was not read");
            Check(whole.Result.Length == 200_000, $"read {whole.Result.Length} of 200000 bytes");
            _ = sent.ContinueWith(_ => { });
        }

        // Half a body, then silence with the connection open.
        Task<Exception?> read = Task.Run(() =>
        {
            HttpListenerContext stalled = listener.GetContext();
            try
            {
                HttpListenerBodyRead.ReadAll(stalled, stall: stall);
                return null;
            }
            catch (Exception error)
            {
                return error;
            }
        });
        using TcpClient quiet = new TcpClient();
        quiet.Connect(IPAddress.Loopback, port);
        NetworkStream stream = quiet.GetStream();
        byte[] head = Encoding.ASCII.GetBytes(
            $"POST /import HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 100000\r\n\r\n"
        );
        stream.Write(head);
        stream.Write(new byte[1000]);
        Stopwatch watch = Stopwatch.StartNew();
        Check(read.Wait(TimeSpan.FromSeconds(10)), "the stalled read did not end within 10 s");
        Check(
            read.Result is IOException,
            $"the stalled read ended with {read.Result?.GetType().Name ?? "no error"}"
        );
        Check(
            watch.Elapsed < stall * 2 + TimeSpan.FromSeconds(1),
            $"the stalled read took {watch.ElapsedMilliseconds} ms"
        );

        // The listener serves the next request.
        Task<byte[]> next = Task.Run(() =>
            HttpListenerBodyRead.ReadAll(listener.GetContext(), stall: stall)
        );
        using (HttpClient http = new HttpClient())
        {
            _ = http.PostAsync(
                $"http://127.0.0.1:{port}/status",
                new ByteArrayContent(new byte[10])
            );
            Check(
                next.Wait(TimeSpan.FromSeconds(10)),
                "the request after the stalled one was not served"
            );
        }
        Console.WriteLine(
            $"control-body-stall: half a body ended the read in {watch.ElapsedMilliseconds} ms "
                + $"({read.Result!.Message}); the next request was served"
        );
    }
}
