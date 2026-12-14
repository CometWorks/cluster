using System;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.World;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2511: with <c>CLUSTER_TEST_SLOW_LOAD_S</c> set, the world load holds the game thread that long after
/// <see cref="MySession.LoadDataComponents"/>, so <c>MySession.Static</c> exists and its frame counter sits at 0 while
/// the node is registered and heartbeating. The live world loads that slowly; the bench worlds do not.
/// </summary>
internal static class SlowLoadHarness
{
    private static int m_seconds;

    public static void Install()
    {
        if (
            !int.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_TEST_SLOW_LOAD_S"),
                out m_seconds
            )
            || m_seconds <= 0
        )
            return;
        new Harmony("ClusterTestPlugin.SlowLoad").Patch(
            AccessTools.Method(typeof(MySession), nameof(MySession.LoadDataComponents)),
            postfix: new HarmonyMethod(AccessTools.Method(typeof(SlowLoadHarness), nameof(Postfix)))
        );
        Plugin.Log($"slow load: {m_seconds} s after LoadDataComponents (SE-2511)");
    }

    private static void Postfix()
    {
        int seconds = Interlocked.Exchange(ref m_seconds, 0); // the first load only
        if (seconds <= 0)
            return;
        Plugin.Log(
            $"slow load: holding the game thread {seconds} s, frame {MySession.Static?.GameplayFrameCounter}"
        );
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Plugin.Log("slow load: done");
    }
}
