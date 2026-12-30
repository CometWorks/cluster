using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game.ObjectBuilders.Components.Contracts;

namespace ClusterPlugin;

/// <summary>
/// SE-2130: the grids that contracts point at, which the Registry's cleanup of offline NPC units keeps
/// (ClusterRegistry/OfflineNpcCleanup.cs). The World Authority holds the contracts, so it tells the Registry: the game's
/// own active contracts, and what a plugin with contracts of its own hands to <see cref="Slot"/>. The Registry keeps the
/// last list of each source over its restarts and removes nothing before it has the first one.
/// </summary>
public static class ContractTargets
{
    /// <summary><c>Action&lt;string,long[]&gt;</c>, set on the World Authority only: the name of the source and every grid
    /// it wants kept, in place of its last list. Any thread.</summary>
    public const string Slot = "CometWorks.Cluster.KeptGrids.v1";
    internal const string GameContracts = "contracts";
    private const double CheckMilliseconds = 5000;
    private const double RepeatMilliseconds = 60000;

    private sealed record Sent(string Grids, double At);

    private static readonly HttpClient Gateway = ClusterHttp.Client(TimeSpan.FromSeconds(15));
    private static readonly ConcurrentDictionary<string, long[]> Kept = new();
    private static readonly ConcurrentDictionary<string, Sent> Told = new();
    private static double m_next;
    private static Task m_sending = Task.CompletedTask;

    public static void Install()
    {
        ClusterRuntime.AuthorizeRegistryClient(Gateway);
        AppDomain.CurrentDomain.SetData(Slot, (Action<string, long[]>)Keep);
    }

    private static void Keep(string source, long[] grids) =>
        Kept[source] = grids.Where(id => id != 0).Distinct().Order().ToArray();

    /// <summary>Game thread of the World Authority.</summary>
    public static void Update()
    {
        double now = ClusterRuntime.LocalMilliseconds;
        if (
            now < m_next
            || !m_sending.IsCompleted
            || NpcCensusService.GatewayRoot == null
            || MySession.Static?.Ready != true
            || MySession.Static.GetComponent<MySessionComponentContractSystem>() is not { } system
        )
            return;
        m_next = now + CheckMilliseconds;
        Keep(
            GameContracts,
            system
                .m_activeContracts.Values.SelectMany(contract => Of(contract.GetObjectBuilder()))
                .ToArray()
        );
        var due = new List<(string Source, long[] Grids, string Text)>();
        foreach ((string source, long[] grids) in Kept)
        {
            string text = string.Join(",", grids);
            if (
                !Told.TryGetValue(source, out Sent sent)
                || sent.Grids != text
                || now - sent.At > RepeatMilliseconds
            )
                due.Add((source, grids, text));
        }
        if (due.Count > 0)
            m_sending = Task.Run(() => Send(due, now));
    }

    /// <summary>The grids a contract points at. A bounty points at a player and a delivery at a station.</summary>
    internal static IEnumerable<long> Of(MyObjectBuilder_Contract contract) =>
        contract switch
        {
            MyObjectBuilder_ContractFind find => [find.GridId],
            MyObjectBuilder_ContractRepair repair => [repair.GridId],
            MyObjectBuilder_ContractEscort escort => [escort.GridId],
            MyObjectBuilder_ContractGridHauling hauling => [hauling.GridId],
            MyObjectBuilder_ContractSalvage salvage =>
            [
                salvage.GridEntityId,
                salvage.TrackedEntityId,
            ],
            _ => [],
        };

    private static async Task Send(List<(string Source, long[] Grids, string Text)> due, double now)
    {
        try
        {
            foreach ((string source, long[] grids, string text) in due)
            {
                using HttpResponseMessage response = await Gateway
                    .PostAsync(
                        NpcCensusService.GatewayRoot + "/registry/npc-offline-cleanup/keep",
                        new StringContent(
                            JsonSerializer.Serialize(new { source, grids }),
                            Encoding.UTF8,
                            "application/json"
                        )
                    )
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                Told[source] = new Sent(text, now);
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] grids of contracts not told to the Registry: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }
}
