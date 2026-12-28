using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace ClusterPlugin;

/// <summary>
/// SE-3241: the views the Gateway sent for clients that change to this node, each under the name of that one change. A
/// view is large, so the node keeps it while the client isn't ready: the Gateway asks again without it. And when the
/// answer to an adoption is lost, the same change asked for again doesn't adopt the client a second time.
/// SE-3074: a source in the target's region sends the view here itself, and keeps its own copy the same way for a Gateway
/// that needs it after all.
/// </summary>
internal static class ViewTransfers
{
    /// <summary>The Gateway asks again within a second, or never: the client left, its body went elsewhere, or the
    /// Gateway itself was started again.</summary>
    private const int KeepMs = 60_000;

    private static readonly ConcurrentDictionary<
        ulong,
        (string Change, ClientHandoverState View)
    > Held = new();

    /// <summary>The last change of each client, and whether its adoption went through.</summary>
    private static readonly Dictionary<ulong, (string Change, bool Done)> Adopted = new();

    /// <summary>The way within a region takes milliseconds. After this the view goes through the Gateway.</summary>
    private const int SendMs = 1000;

    private static readonly HttpClient Peers = PeerClient();

    private static HttpClient PeerClient()
    {
        HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(10));
        ClusterRuntime.AuthorizeRegistryClient(client);
        return client;
    }

    /// <summary>SE-3074: the source of a change gives the view to its target. Null once the target has it, else why not.
    /// </summary>
    internal static async Task<string> Send(string target, ulong client, string change, byte[] view)
    {
        try
        {
            using CancellationTokenSource late = new(SendMs);
            string control = SpawnDirectorService.ResolveNodeControl(target).Control;
            using ByteArrayContent body = new(view);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using HttpResponseMessage answer = await Peers
                .PostAsync(
                    $"{control.TrimEnd('/')}/cluster/view-hold?client={client}&change={Uri.EscapeDataString(change)}",
                    body,
                    late.Token
                )
                .ConfigureAwait(false);
            return answer.IsSuccessStatusCode ? null : $"it answered {(int)answer.StatusCode}";
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    internal static void Hold(
        ulong client,
        string change,
        ClientHandoverState view,
        int keepMs = KeepMs
    )
    {
        var entry = (change, view);
        Held[client] = entry;
        Task.Delay(keepMs)
            .ContinueWith(_ =>
                Held.TryRemove(
                    new KeyValuePair<ulong, (string, ClientHandoverState)>(client, entry)
                )
            );
    }

    /// <summary>Null: this change's view isn't here.</summary>
    internal static ClientHandoverState Take(ulong client, string change) =>
        Held.TryRemove(client, out var held) && held.Change == change ? held.View : null;

    /// <summary>A view comes: what an earlier change left is of no use any more.</summary>
    internal static void Drop(ulong client) => Held.TryRemove(client, out _);

    /// <summary>Game thread: <paramref name="adopt"/>, but once per change. False: it was done before.</summary>
    internal static bool Once(ulong client, string change, Action adopt)
    {
        lock (Adopted)
        {
            if (change != null)
            {
                if (Adopted.TryGetValue(client, out var last) && last.Change == change)
                    return last.Done
                        ? false
                        : throw new InvalidOperationException("This adoption failed before");
                Adopted[client] = (change, false);
            }
            adopt();
            if (change != null)
                Adopted[client] = (change, true);
            return true;
        }
    }

    internal static bool IsAdopted(ulong client, string change)
    {
        lock (Adopted)
            return change != null
                && Adopted.TryGetValue(client, out var last)
                && last == (change, true);
    }

    internal static bool SelfTest()
    {
        const ulong client = 1,
            other = 2;
        ClientHandoverState first = new(),
            second = new();
        Hold(client, "a", first);
        bool right = Take(other, "a") == null && Take(client, "a") == first;
        // Taken once, and never by another change.
        right &= Take(client, "a") == null;
        Hold(client, "a", first);
        right &= Take(client, "b") == null && Take(client, "a") == null;
        Hold(client, "a", first);
        Drop(client);
        right &= Take(client, "a") == null;
        // Nobody asks again. The later view of the same client stays its full time.
        Hold(client, "a", first, 50);
        Hold(client, "b", second, 5000);
        Hold(other, "c", first, 50);
        System.Threading.Thread.Sleep(300);
        right &= Take(client, "b") == second && !Held.ContainsKey(other);

        int adopted = 0;
        void Adopt() => adopted++;
        right &= Once(client, "a", Adopt) && !Once(client, "a", Adopt) && adopted == 1;
        right &= IsAdopted(client, "a") && !IsAdopted(client, "b") && !IsAdopted(other, "a");
        right &= Once(other, "a", Adopt) && Once(client, "b", Adopt) && adopted == 3;
        // An older Gateway names no change.
        right &= Once(client, null, Adopt) && Once(client, null, Adopt) && adopted == 5;
        foreach (ulong one in new[] { client, other })
            Adopted.Remove(one);
        return right;
    }
}
