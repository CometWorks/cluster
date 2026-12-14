using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>Hold one outbound confirmation until released or the origin process exits.</summary>
internal static class ContractConfirmHoldRoutes
{
    private static long m_contract;
    private static int m_held;
    private static bool m_patched;

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/contract-test-hold-confirm",
            context =>
            {
                long contract = long.Parse(
                    TestRoutes.Query(context, "contract"),
                    CultureInfo.InvariantCulture
                );
                if (contract < 0)
                    throw new ArgumentOutOfRangeException(nameof(contract));
                if (!m_patched)
                {
                    // Not ContractLedger.Send: its exception filter (catch ... when) is a block Harmony cannot
                    // rewrite ("Incorrect code generation for exception block", since #196).
                    var channel = AccessTools.TypeByName("ClusterPlugin.GlobalStateChannel");
                    var send =
                        AccessTools.Method(channel, "SendCommandCore")
                        ?? throw new MissingMethodException("GlobalStateChannel.SendCommandCore");
                    new Harmony("ClusterTestPlugin.ContractConfirmHold").Patch(
                        send,
                        prefix: new HarmonyMethod(
                            typeof(ContractConfirmHoldRoutes),
                            nameof(BeforeSend)
                        )
                    );
                    m_patched = true;
                }
                Interlocked.Exchange(ref m_held, 0);
                Interlocked.Exchange(ref m_contract, contract);
                TestRoutes.Json(context, 200, new { contract });
            }
        );
        TestRoutes.Add(
            "GET",
            "/contract-test-hold-confirm",
            context => TestRoutes.Json(context, 200, new { held = Volatile.Read(ref m_held) })
        );
    }

    private static void BeforeSend(string subsystem, string payload)
    {
        if (subsystem != "contracts" || Interlocked.Read(ref m_contract) == 0)
            return;
        using var request = JsonDocument.Parse(payload);
        var root = request.RootElement;
        if (
            root.GetProperty("Kind").GetString() != "Confirm"
            || root.GetProperty("ContractId").GetInt64() != Interlocked.Read(ref m_contract)
        )
            return;
        // An unanswered command: ContractLedger.Send gives up after its retry and the worker asks again later.
        Interlocked.Increment(ref m_held);
        throw new TimeoutException("confirmation held by the test");
    }
}
