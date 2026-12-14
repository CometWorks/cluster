using System;
using System.Threading;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>
/// #1271 bench route: lose the World Authority's next answers to this node's commands of one global-state
/// subsystem, the way a lost frame on the way back loses them. A Harmony prefix on the cluster plugin's
/// <c>GlobalStateChannel.ReceiveAtReplica</c>, installed on first arm, on this test plugin only; inert while nothing
/// is armed. The command still runs at the World Authority; only its Response never reaches the waiting sender.
/// SE-2334: <c>kill=1</c> kills this node process (SIGKILL) as the last armed Response arrives, so the node dies right
/// after the World Authority decided a command and before the node acted on its answer.
/// </summary>
internal static class CommandResponseDropRoutes
{
    private static string m_subsystem;
    private static long m_armed;
    private static long m_dropped;
    private static long m_delayMs;
    private static bool m_patched;
    private static volatile bool m_kill;

    public static void Register()
    {
        // POST /test-drop-command-responses?subsystem=&count=[&delayMs=][&kill=1] - arm: drop the next `count` Responses of
        // `subsystem`, or with delayMs hold each that long and then deliver it (SE-2211: a reply that arrives after a
        // newer sample did), and with kill=1 kill this process at the last of them.
        TestRoutes.Add(
            "POST",
            "/test-drop-command-responses",
            context =>
            {
                string subsystem = TestRoutes.Query(context, "subsystem");
                long count = long.Parse(
                    TestRoutes.Query(context, "count"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                ArgumentOutOfRangeException.ThrowIfNegative(count);
                string delay = TestRoutes.Query(context, "delayMs", "");
                long delayMs = string.IsNullOrEmpty(delay)
                    ? 0
                    : long.Parse(delay, System.Globalization.CultureInfo.InvariantCulture);
                bool kill = TestRoutes.Query(context, "kill", "0") == "1";
                lock (typeof(CommandResponseDropRoutes))
                {
                    EnsurePatched();
                    m_subsystem = subsystem;
                    m_kill = kill;
                    Interlocked.Exchange(ref m_armed, count);
                    Interlocked.Exchange(ref m_dropped, 0);
                    Interlocked.Exchange(ref m_delayMs, delayMs);
                }
                Plugin.Log(
                    $"command-response-drop armed subsystem={subsystem} count={count} kill={kill} (#1271)"
                );
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        armed = count,
                        subsystem,
                        delayMs,
                        kill,
                    }
                );
            }
        );
        // GET /test-drop-command-responses - how many Responses were dropped since the last arm, and how many are left.
        TestRoutes.Add(
            "GET",
            "/test-drop-command-responses",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        subsystem = m_subsystem,
                        armed = Interlocked.Read(ref m_armed),
                        dropped = Interlocked.Read(ref m_dropped),
                    }
                )
        );
    }

    private static void EnsurePatched()
    {
        if (m_patched)
            return;
        var channel =
            AccessTools.TypeByName("ClusterPlugin.GlobalStateChannel")
            ?? throw new TypeLoadException("ClusterPlugin.GlobalStateChannel");
        var original =
            AccessTools.Method(channel, "ReceiveAtReplica")
            ?? throw new MissingMethodException("GlobalStateChannel.ReceiveAtReplica");
        new Harmony("ClusterTestPlugin.CommandResponseDrop").Patch(
            original,
            prefix: new HarmonyMethod(
                AccessTools.Method(
                    typeof(CommandResponseDropRoutes),
                    nameof(ReceiveAtReplicaPrefix)
                )
            )
        );
        m_patched = true;
    }

    private static bool ReceiveAtReplicaPrefix(object envelope)
    {
        if (Interlocked.Read(ref m_armed) <= 0)
            return true;
        var fields = Traverse.Create(envelope);
        if (
            fields.Property("Kind").GetValue<string>() != "Response"
            || fields.Property("Subsystem").GetValue<string>() != m_subsystem
        )
            return true;
        if (Interlocked.Decrement(ref m_armed) < 0)
        {
            Interlocked.Increment(ref m_armed);
            return true;
        }
        Interlocked.Increment(ref m_dropped);
        long delayMs = Interlocked.Read(ref m_delayMs);
        if (delayMs > 0)
        {
            Plugin.Log(
                $"command-response-drop held subsystem={m_subsystem} sequence={fields.Property("Sequence").GetValue()} ms={delayMs} (SE-2211)"
            );
            Thread.Sleep((int)delayMs);
            return true;
        }
        Plugin.Log(
            $"command-response-drop dropped subsystem={m_subsystem} sequence={fields.Property("Sequence").GetValue()} (#1271)"
        );
        if (m_kill && Interlocked.Read(ref m_armed) == 0)
        {
            Plugin.Log("command-response-drop killing this node (SE-2334)");
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }
        return false;
    }
}
