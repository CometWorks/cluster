using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using VRage;
using VRageMath;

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
        // World Authority: POST /safezone-test-report?origin=&block=&x=&y=&z= - a node's report of one zone, without the
        // node. POST /safezone-test-expire?origins=a,b - as if those nodes had last reported 30 s ago.
        TestRoutes.Add(
            "POST",
            "/safezone-test-report",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                double x = TestRoutes.Double(context, "x"),
                    y = TestRoutes.Double(context, "y"),
                    z = TestRoutes.Double(context, "z");
                var zone = new MyObjectBuilder_SafeZone
                {
                    EntityId = block + 1,
                    SafeZoneBlockId = block,
                    Enabled = true,
                    Radius = 25,
                    PositionAndOrientation = new MyPositionAndOrientation(
                        MatrixD.CreateTranslation(x, y, z)
                    ),
                };
                string xml = (string)
                    AccessTools
                        .Method(AccessTools.TypeByName("ClusterPlugin.AdminSafeZones"), "ToXml")
                        .Invoke(null, new object[] { zone });
                string payload = JsonSerializer.Serialize(
                    new
                    {
                        Origin = TestRoutes.Query(context, "origin"),
                        Zones = new[]
                        {
                            new
                            {
                                i = block,
                                o = 0L,
                                b = 0L,
                            },
                        },
                        Revision = 1L,
                        Base = 0L,
                        Blocks = new[] { block },
                        Copies = new[]
                        {
                            new
                            {
                                Block = block,
                                Epoch = 1L,
                                X = x,
                                Y = y,
                                Z = z,
                                Radius = 25.0,
                                Xml = xml,
                            },
                        },
                    }
                );
                AccessTools
                    .Method(Ledger, "ReceiveReport")
                    .Invoke(null, new object[] { TestRoutes.Query(context, "origin"), payload });
                TestRoutes.Json(context, 200, new { reported = true });
            }
        );
        TestRoutes.Add(
            "POST",
            "/safezone-test-expire",
            context =>
            {
                int found = 0;
                lock (AccessTools.Field(Ledger, "Sync").GetValue(null))
                {
                    var origins = (IDictionary)
                        AccessTools.Field(Ledger, "m_origins").GetValue(null);
                    foreach (string origin in TestRoutes.Query(context, "origins").Split(','))
                        if (origins[origin] is { } state)
                        {
                            AccessTools.Field(state.GetType(), "Received").SetValue(state, -1e9);
                            found++;
                        }
                }
                TestRoutes.Json(context, 200, new { expired = found });
            }
        );
    }

    private static Type Ledger => AccessTools.TypeByName("ClusterPlugin.SafeZoneLedgerService");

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
