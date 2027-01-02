using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3452: the 404 an HttpListener sends by itself, as while it closes in a Gateway swap, is no answer.
    /// The Gateway's own refusals stay: a 409 still ends the node, and its 404 still says that something is missing.
    /// SE-3453: nor is the empty 200 it ends an open request with.</summary>
    private static void ClosingListener()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("closing-listener: " + message);
        }
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        string root = "http://127.0.0.1:" + port;
        using var listener = new HttpListener();
        // Outside its prefixes the listener answers like one whose prefixes are already removed.
        listener.Prefixes.Add(root + "/registry/");
        listener.Start();
        Task serving = Task.Run(() =>
        {
            for (int i = 0; i < 2; i++)
            {
                HttpListenerContext context = listener.GetContext();
                context.Response.StatusCode = context.Request.Url.AbsolutePath.EndsWith("/fenced")
                    ? 409
                    : 404;
                context.Response.ContentType = "application/json";
                context.Response.Close(Encoding.UTF8.GetBytes("{}"), false);
            }
        });
        using HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(5));
        HttpRequestException Failure(string path)
        {
            try
            {
                using HttpResponseMessage response = client
                    .PostAsync(root + path, null)
                    .GetAwaiter()
                    .GetResult();
                ClusterRuntime.ReadRegistryResponse(response).Dispose();
                return null;
            }
            catch (HttpRequestException exception)
            {
                return exception;
            }
        }
        using (var plain = new HttpClient())
        using (HttpResponseMessage raw = plain.GetAsync(root + "/gone").GetAwaiter().GetResult())
            Check(raw.StatusCode == HttpStatusCode.NotFound, "the listener answers with a 404");

        HttpRequestException closing = Failure("/gone");
        Check(
            closing != null && !ClusterRuntime.IsDefinitiveRejection(closing),
            "a closing listener does not end the node"
        );
        Check(SaveRetryPolicy.RegistryNoAnswer(closing), "it counts as no answer");
        Check(WeaponRelay.NotTaken(closing), "nobody took the request");
        Check(
            !ClusterModChannelService.OutcomeUnknown(closing),
            "a mod message to a closing node goes to the next one"
        );
        Check(
            ClusterRuntime.IsDefinitiveRejection(Failure("/registry/fenced")),
            "a fenced node still ends"
        );
        Check(
            Failure("/registry/missing")?.StatusCode == HttpStatusCode.NotFound,
            "the Gateway's own 404 passes"
        );
        serving.GetAwaiter().GetResult();

        // A request the listener took, and nobody has answered when it closes.
        Task<HttpResponseMessage> CutShort(HttpClient caller)
        {
            using var closes = new HttpListener();
            closes.Prefixes.Add(root + "/save/");
            closes.Start();
            Task<HttpResponseMessage> call = caller.PostAsync(root + "/save/", null);
            closes.GetContext();
            closes.Close();
            return call;
        }
        listener.Close();
        using (var plain = new HttpClient())
        using (HttpResponseMessage raw = CutShort(plain).GetAwaiter().GetResult())
            Check(
                raw.StatusCode == HttpStatusCode.OK
                    && raw.Content.ReadAsStringAsync().GetAwaiter().GetResult() == "",
                "a closing listener answers an open request with an empty 200"
            );
        HttpRequestException cut = null;
        try
        {
            using HttpResponseMessage taken = CutShort(client).GetAwaiter().GetResult();
        }
        catch (HttpRequestException exception)
        {
            cut = exception;
        }
        Check(cut != null && SaveRetryPolicy.RegistryNoAnswer(cut), "the empty 200 is no answer");
        Check(!ClusterRuntime.IsDefinitiveRejection(cut), "it does not end the node");
        Check(!WeaponRelay.NotTaken(cut), "the request may have been taken");
        Check(
            ClusterModChannelService.OutcomeUnknown(cut),
            "a mod message it may have taken is not delivered twice"
        );

        bool Stored(string answer)
        {
            try
            {
                GhostGrids.RequireStored(answer);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
        Check(Stored("{\"kept\":true}"), "a save the Registry kept is stored");
        Check(Stored("{\"kept\":false}"), "so is one it holds already, or a newer one");
        foreach (string answer in new[] { "", "{}", "null", "{\"kept\":tr" })
            Check(!Stored(answer), "a save is sent again after the answer '" + answer + "'");
    }
}
