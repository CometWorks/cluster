using System;
using System.Threading;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2209 bench route: hold the game thread after the next async contract settlement was queued
/// (<c>ContractLedger.TrySettleAsync</c>) and before vanilla's transition journals its payments, the way a slow disk under
/// the journal's fsync would. A Harmony postfix installed on first arm; inert while nothing is armed.
/// </summary>
internal static class SettleTransitionHoldRoutes
{
    private static long m_holdMs;
    private static bool m_patched;

    public static void Register() =>
        // POST /test-hold-settle-transition?ms= - the next async Finish or Fail waits `ms` before its transition runs.
        TestRoutes.Add(
            "POST",
            "/test-hold-settle-transition",
            context =>
            {
                long ms = TestRoutes.Long(context, "ms");
                lock (typeof(SettleTransitionHoldRoutes))
                {
                    if (!m_patched)
                    {
                        var ledger =
                            AccessTools.TypeByName("ClusterPlugin.ContractLedger")
                            ?? throw new TypeLoadException("ClusterPlugin.ContractLedger");
                        new Harmony("ClusterTestPlugin.SettleTransitionHold").Patch(
                            AccessTools.Method(ledger, "TrySettleAsync")
                                ?? throw new MissingMethodException(
                                    "ContractLedger.TrySettleAsync"
                                ),
                            postfix: new HarmonyMethod(
                                typeof(SettleTransitionHoldRoutes),
                                nameof(Postfix)
                            )
                        );
                        m_patched = true;
                    }
                    Interlocked.Exchange(ref m_holdMs, ms);
                }
                Plugin.Log($"settle-transition-hold armed ms={ms} (SE-2209)");
                TestRoutes.Json(context, 200, new { holdMs = ms });
            }
        );

    private static void Postfix(bool __result)
    {
        long ms = Interlocked.Exchange(ref m_holdMs, 0);
        if (!__result || ms <= 0)
            return;
        Plugin.Log($"settle-transition-hold: holding the transition {ms} ms (SE-2209)");
        Thread.Sleep(TimeSpan.FromMilliseconds(ms));
    }
}
