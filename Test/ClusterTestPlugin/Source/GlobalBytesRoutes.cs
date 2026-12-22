using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-2947 bench route: how much global state this process sends, per subsystem and kind of message, from the
/// first call on. The prefix is installed by that call.</summary>
internal static class GlobalBytesRoutes
{
    private static readonly Dictionary<string, (long Count, long Bytes)> Sent = new();
    private static bool m_patched;

    public static void Register()
    {
        // GET /global-test-bytes?subsystem= -> {"Request": {count, bytes}, "Broadcast": ..., "Snapshot": ...}
        TestRoutes.Add(
            "GET",
            "/global-test-bytes",
            context =>
            {
                string prefix = TestRoutes.Query(context, "subsystem") + "/";
                lock (Sent)
                {
                    EnsurePatched();
                    TestRoutes.Json(
                        context,
                        200,
                        Sent.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                            .ToDictionary(
                                entry => entry.Key.Substring(prefix.Length),
                                entry => new
                                {
                                    count = entry.Value.Count,
                                    bytes = entry.Value.Bytes,
                                }
                            )
                    );
                }
            }
        );
    }

    private static void EnsurePatched()
    {
        if (m_patched)
            return;
        Type channel =
            AccessTools.TypeByName("ClusterPlugin.GlobalStateChannel")
            ?? throw new TypeLoadException("ClusterPlugin.GlobalStateChannel");
        MethodInfo send = channel
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == "TrySend" && method.GetParameters().Length == 2);
        new Harmony("ClusterTestPlugin.GlobalBytes").Patch(
            send,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(GlobalBytesRoutes), nameof(Count)))
        );
        m_patched = true;
    }

    private static void Count(object __0)
    {
        Type envelope = __0.GetType();
        string key =
            envelope.GetProperty("Subsystem").GetValue(__0)
            + "/"
            + envelope.GetProperty("Kind").GetValue(__0);
        long bytes = JsonSerializer.SerializeToUtf8Bytes(__0, envelope).Length;
        lock (Sent)
        {
            Sent.TryGetValue(key, out var total);
            Sent[key] = (total.Count + 1, total.Bytes + bytes);
        }
    }
}
