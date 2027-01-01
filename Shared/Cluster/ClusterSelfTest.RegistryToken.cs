using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3344: every client of <see cref="ClusterHttp"/> sends the join token to the registry, also one that
    /// nobody authorized, and to nobody else.</summary>
    private static void RegistryToken()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("registry-token: " + message);
        }
        static HttpRequestMessage Authorized(bool registry, string own, string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "http://10.0.0.1:1/registry/x");
            if (own != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", own);
            ClusterHttp.Authorize(request, registry, token);
            return request;
        }
        static string Token(HttpRequestMessage request) => request.Headers.Authorization?.Parameter;
        Check(Token(Authorized(true, null, "join")) == "join", "the registry gets the join token");
        Check(Token(Authorized(true, "admin", "join")) == "admin", "another credential stays");
        Check(Token(Authorized(false, null, "join")) == null, "a peer doesn't get it");
        Check(Token(Authorized(true, null, " ")) == null, "no token, no header");

        // Through a real client that nobody authorized
        var sent = new CapturedRequests();
        using HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(5), sent);
        void Send(string url) => client.GetAsync(url).GetAwaiter().GetResult().Dispose();
        Send("http://192.0.2.1:1/registry/x");
        Check(Token(sent.Last) == null, "a request to another address has no token");
        if (
            ClusterHttp.RegistryAuthority is { } registry
            && ClusterRuntime.RegistryToken is { } join
        )
        {
            Send(registry + "/registry/npc-offline-cleanup/keep");
            Check(Token(sent.Last) == join, "a client that nobody authorized sends the token");
        }
    }

    private sealed class CapturedRequests : HttpMessageHandler
    {
        internal HttpRequestMessage Last;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));
        }
    }
}
