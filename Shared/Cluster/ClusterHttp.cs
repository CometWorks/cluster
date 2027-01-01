using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using ClusterProtocol;

namespace ClusterPlugin;

/// <summary>
/// T-0321: every HTTP client the node opens to the registry or to a peer node. One handler in front of all of
/// them, so six rules hold for every route without touching each call site:
/// <list type="bullet">
/// <item>the node's identity headers (node, epoch, host, pid) ride along, so the other side can log who asked;</item>
/// <item>a request to the registry without a credential of its own gets the join token (SE-3344);</item>
/// <item>each call is counted under its CHANNELS.md id and path, local or lan (<see cref="TransportCounters"/>);</item>
/// <item>an explicit credential rejection (<see cref="ClusterNet.RejectionCode"/>) is acted on: from the REGISTRY it
/// fences and exits this node; from a PEER it is reported to the registry and the caller carries on;</item>
/// <item>the 404 of a listener that is closing is no answer (<see cref="FromClosedListener"/>, SE-3452);</item>
/// <item>nor is its empty 200 (<see cref="CutByClosingListener"/>, SE-3453).</item>
/// </list>
/// Timeouts, connection errors and 5xx pass through untouched: they are never a rejection.
/// </summary>
internal static class ClusterHttp
{
    internal static HttpClient Client(TimeSpan timeout) => Client(timeout, new HttpClientHandler());

    internal static HttpClient Client(TimeSpan timeout, HttpMessageHandler inner) =>
        new HttpClient(new Handler { InnerHandler = inner }) { Timeout = timeout };

    private static string s_registryAuthority;

    /// <summary>The registry's scheme://host:port, from CLUSTER_GATEWAY_REGISTRY; null when not clustered.</summary>
    internal static string RegistryAuthority
    {
        get
        {
            string cached = Volatile.Read(ref s_registryAuthority);
            if (cached != null)
                return cached.Length == 0 ? null : cached;
            string value = Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY");
            string authority =
                !string.IsNullOrWhiteSpace(value)
                && Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri uri)
                    ? uri.GetLeftPart(UriPartial.Authority)
                    : string.Empty;
            Volatile.Write(ref s_registryAuthority, authority);
            return authority.Length == 0 ? null : authority;
        }
    }

    internal static bool IsRegistry(Uri uri) =>
        uri != null
        && RegistryAuthority != null
        && string.Equals(
            uri.GetLeftPart(UriPartial.Authority),
            RegistryAuthority,
            StringComparison.OrdinalIgnoreCase
        );

    internal static string NodeHost =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLUSTER_NODE_HOST"))
            ? Environment.MachineName
            : Environment.GetEnvironmentVariable("CLUSTER_NODE_HOST");

    private static void Stamp(HttpRequestMessage request)
    {
        string node = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
        if (string.IsNullOrWhiteSpace(node) || request.Headers.Contains(ClusterNet.NodeHeader))
            return;
        request.Headers.TryAddWithoutValidation(ClusterNet.NodeHeader, node);
        request.Headers.TryAddWithoutValidation(
            ClusterNet.EpochHeader,
            Interlocked
                .Read(ref ClusterRuntime.RegistryNodeEpoch)
                .ToString(CultureInfo.InvariantCulture)
        );
        request.Headers.TryAddWithoutValidation(ClusterNet.HostHeader, NodeHost);
        request.Headers.TryAddWithoutValidation(
            ClusterNet.PidHeader,
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
        );
    }

    /// <summary>SE-3344: a client that nobody authorized worked in every test, since the Gateway lets loopback in without
    /// a token, and was refused on a cluster with a LAN address. Peers never get the token from here.</summary>
    internal static void Authorize(HttpRequestMessage request, bool registry, string token)
    {
        if (registry && request.Headers.Authorization == null && !string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static void Observe(
        HttpRequestMessage request,
        HttpResponseMessage response,
        long started,
        string body
    )
    {
        Uri uri = request.RequestUri;
        if (uri == null)
            return;
        bool registry = IsRegistry(uri);
        try
        {
            long bytes =
                (request.Content?.Headers.ContentLength ?? 0)
                + (response.Content?.Headers.ContentLength ?? 0);
            TransportCounters.Count(
                ClusterNet.ChannelOf(
                    registry,
                    fromNode: true,
                    uri.AbsolutePath,
                    request.Method.Method
                ),
                incoming: false,
                TransportCounters.PathTo(uri.Host),
                bytes,
                Stopwatch.GetElapsedTime(started)
            );
        }
        catch (Exception) { }
        if (body == null)
            return;
        ClusterNet.CredentialAction action = ClusterNet.OnAnswer(
            registry,
            (int)response.StatusCode,
            body
        );
        if (action == ClusterNet.CredentialAction.None)
            return;
        string code = ClusterNet.RejectionCode((int)response.StatusCode, body);
        string token = ClusterNet.Bearer(request.Headers.Authorization?.ToString());
        if (action == ClusterNet.CredentialAction.ExitNode)
            ClusterRuntime.RegistryCredentialRejected(uri, code, token);
        else
            ClusterRuntime.PeerCredentialRejected(uri, code, body, token);
    }

    private static readonly string TestRegistryCutFile = string.IsNullOrWhiteSpace(
        Environment.GetEnvironmentVariable("CLUSTER_TEST_REGISTRY_CUT_FILE")
    )
        ? null
        : Environment.GetEnvironmentVariable("CLUSTER_TEST_REGISTRY_CUT_FILE");

    private static bool MayBeRejection(HttpResponseMessage response) =>
        (int)response.StatusCode is 401 or 403;

    /// <summary>
    /// SE-3452: an HttpListener that is closing answers the requests on its open connections itself, with a 404 in
    /// HTML. Nobody ran the request, so it must count like a refused connection: a Gateway swap ended nodes that took
    /// it for a rejection. The Gateway's and the nodes' own 404s are JSON or plain text and pass.
    /// </summary>
    private static bool FromClosedListener(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.NotFound
        && response.Content?.Headers.ContentType?.MediaType == "text/html";

    /// <summary>
    /// SE-3453: an HttpListener that is closing ends every open request with its default answer, an empty 200 without
    /// a Content-Type. The request may have run or not, so it counts like a lost connection and is asked again. The
    /// Gateway and the nodes name a Content-Type in every 200 of their own.
    /// </summary>
    private static bool CutByClosingListener(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.OK
        && response.Content?.Headers.ContentType == null
        && (response.Content?.Headers.ContentLength ?? 0) == 0;

    private sealed class Handler : DelegatingHandler
    {
        private static long s_pools;

        /// <summary>This handler's connection pool, for the test link knob's new-connection charge.</summary>
        private readonly long m_pool = Interlocked.Increment(ref s_pools);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            // SE-2340 bench seam (P1-SELF-FENCE): while this file exists the registry does not answer this node, as on
            // a link that drops packets - the request waits until the caller's timeout cancels it. Never set in
            // production.
            if (
                TestRegistryCutFile != null
                && IsRegistry(request.RequestUri)
                && System.IO.File.Exists(TestRegistryCutFile)
            )
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken)
                    .ConfigureAwait(false);
            Stamp(request);
            Authorize(request, IsRegistry(request.RequestUri), ClusterRuntime.RegistryToken);
            long started = Stopwatch.GetTimestamp();
            if (TestLinkDelay.Group != null)
                request.Headers.TryAddWithoutValidation(
                    TestLinkDelay.GroupHeader,
                    TestLinkDelay.Group
                );
            await TestLinkDelay.Delay(request.RequestUri, m_pool).ConfigureAwait(false); // SE-2193, SE-2192
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (FromClosedListener(response))
            {
                response.Dispose();
                throw new HttpRequestException(
                    HttpRequestError.ConnectionError,
                    "the listener at " + request.RequestUri?.Authority + " is closing"
                );
            }
            if (CutByClosingListener(response))
            {
                response.Dispose();
                throw new HttpRequestException(
                    HttpRequestError.ResponseEnded,
                    "the listener at "
                        + request.RequestUri?.Authority
                        + " closed before it answered"
                );
            }
            await TestLinkDelay
                .AfterResponse(
                    request.RequestUri,
                    request.Content?.Headers.ContentLength,
                    response.Content?.Headers.ContentLength
                )
                .ConfigureAwait(false); // SE-2221
            string body = null;
            if (MayBeRejection(response) && response.Content != null)
            {
                // Buffered, so the caller still reads the same body after us.
                await response.Content.LoadIntoBufferAsync().ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            Observe(request, response, started, body);
            return response;
        }

        protected override HttpResponseMessage Send(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }
}
