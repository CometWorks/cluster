using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Sandbox.Game.World;

namespace ClusterPlugin;

/// <summary>
/// SE-3366: grids that stay loaded with nobody near, for a plugin on the World Authority that knows they are in use. The
/// Gateway's placement does it (ClusterRegistry/UnitHold.cs) and forgets the list when it hears nothing for 10 minutes, so
/// it is repeated here.
/// </summary>
public static class KeepLoaded
{
    /// <summary><c>Action&lt;string,long[][]&gt;</c>, set on the World Authority only: the name of the source and every
    /// group of grids it wants loaded, in place of its last list. The grids of a group load on one node. Any
    /// thread.</summary>
    public const string Slot = "CometWorks.Cluster.KeepLoaded.v1";
    private const double CheckMilliseconds = 2000;
    private const double RepeatMilliseconds = 30000;

    private static readonly HttpClient Gateway = ClusterHttp.Client(TimeSpan.FromSeconds(15));
    private static readonly ConcurrentDictionary<string, long[][]> Kept = new();
    private static double m_next;
    private static double m_toldAt;
    private static string m_told;
    private static Task m_sending = Task.CompletedTask;

    public static void Install() =>
        AppDomain.CurrentDomain.SetData(
            Slot,
            (Action<string, long[][]>)((source, groups) => Kept[source] = groups)
        );

    /// <summary>Game thread of the World Authority. Says nothing before a plugin has spoken: after a restart of the World
    /// Authority the Gateway's list holds until then.</summary>
    public static void Update()
    {
        double now = ClusterRuntime.LocalMilliseconds;
        if (
            now < m_next
            || !m_sending.IsCompleted
            || Kept.IsEmpty
            || NpcCensusService.GatewayRoot == null
            || MySession.Static?.Ready != true
        )
            return;
        m_next = now + CheckMilliseconds;
        string text = JsonSerializer.Serialize(
            new { groups = Kept.OrderBy(x => x.Key).SelectMany(x => x.Value).ToArray() }
        );
        if (text != m_told || now - m_toldAt > RepeatMilliseconds)
            m_sending = Task.Run(() => Send(text, now));
    }

    private static async Task Send(string text, double now)
    {
        try
        {
            using HttpResponseMessage response = await Gateway
                .PostAsync(
                    NpcCensusService.GatewayRoot + "/registry/units/hold",
                    new StringContent(text, Encoding.UTF8, "application/json")
                )
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            m_told = text;
            m_toldAt = now;
        }
        catch (Exception exception)
        {
            m_next = now + RepeatMilliseconds; // an older Gateway doesn't know the request
            Console.WriteLine(
                "[ClusterPlugin] grids to keep loaded not told to the Registry: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }
}
