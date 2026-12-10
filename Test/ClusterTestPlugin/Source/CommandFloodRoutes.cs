using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ClusterPlugin;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2499: POST /test-command-flood?count= - sends <c>count</c> harmless contract commands (a Withdraw of a contract
/// nobody accepted), 8 at a time, so the World Authority's command ledger evicts its older results.
/// </summary>
internal static class CommandFloodRoutes
{
    internal static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/test-command-flood",
            context =>
            {
                int count = (int)TestRoutes.Long(context, "count");
                int sent = 0,
                    failed = 0;
                Parallel.For(
                    0,
                    count,
                    new ParallelOptions { MaxDegreeOfParallelism = 8 },
                    _ =>
                    {
                        string payload = JsonSerializer.Serialize(
                            new
                            {
                                Kind = "Withdraw",
                                ContractId = 1,
                                AcceptanceOperation = Guid.NewGuid(),
                            }
                        );
                        try
                        {
                            GlobalStateChannel.SendCommand("contracts", payload);
                            Interlocked.Increment(ref sent);
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref failed);
                        }
                    }
                );
                TestRoutes.Json(context, 200, new { sent, failed });
            }
        );
    }
}
