using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VRage.Network;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-3226: a client has at most <see cref="Limit"/> packets of states under way.
/// <para>
/// The game numbers them with one byte and means to stop at 249, but looks for exactly that number, once a frame, and then
/// sends up to seven packets. It mostly steps over it, and the numbers come round while the first ones are still under way
/// or the client stands still. The answer to an old packet then counts for the new one with its number, and the client
/// never gets those states: a block that was switched stays as it was on its screen.
/// </para>
/// </summary>
[HarmonyPatch(typeof(MyClient))]
internal static class StateSyncWindowPatch
{
    /// <summary>With 420 packets a second that is a round trip of 480 ms. The rest up to 256 is for packets that others
    /// overtook: their numbers must not be in use again when they arrive.</summary>
    internal const int Limit = 200;

    /// <summary>So late the answer to a packet can come although the client has answered newer ones: after a lost
    /// packet on the way.</summary>
    internal const int LateMilliseconds = 2000;

    /// <summary>No number is given out further ahead of the newest answer than this.</summary>
    internal const int Most = 240;

    /// <summary>The way out: a client that has answered for so long, but nothing that is under way, gets it all again. The
    /// longest seen was 12 s, in a client that had just joined.</summary>
    internal const int GiveUpMilliseconds = 30_000;

    internal sealed class Window
    {
        private readonly long[] sentAt = new long[256]; // 0: answered
        private int again;
        private int newest = -1;
        private long answeredAt,
            waited;

        public void Sent(byte id, long now) => sentAt[id] = now;

        public void Answered(byte id) => sentAt[id] = 0;

        /// <summary>Moves on to the number before the next one to use. It leaves out those whose answer can still come:
        /// that would count for the new packet. False: there is none for now.</summary>
        public bool Next(ref byte last, byte newest, long now)
        {
            byte at = last;
            while (sentAt[(byte)(at + 1)] is not 0 and var sent && now - sent < LateMilliseconds)
                if (UnderWay(++at, newest) >= Most)
                    return false;
            last = at;
            return true;
        }

        /// <summary>The number before the one for another empty packet when all are used up: one of the last 16 by turns.
        /// The client throws a number away that it has just had.</summary>
        public byte Again(byte last)
        {
            again = (again + 1) % 16;
            Answered((byte)(last - again));
            return (byte)(last - again - 1);
        }

        /// <summary>The client has answered. True: it's time to give up on what is under way. Only the time in which the
        /// client answers counts, at most 1 s from one answer to the next: one that stands still answers nothing.</summary>
        public bool GivesUp(byte newestAnswer, bool full, long now)
        {
            if (!full || newest != newestAnswer)
                (newest, waited) = (newestAnswer, 0);
            else
                waited += Math.Min(now - answeredAt, 1000);
            answeredAt = now;
            if (waited < GiveUpMilliseconds)
                return false;
            waited = 0;
            return true;
        }
    }

    private static readonly ConditionalWeakTable<MyClient, Window> Windows = new();

    /// <summary>How many packets were sent after the newest that the client has answered.</summary>
    internal static int UnderWay(byte sent, byte answered) => (byte)(sent - answered);

    private static bool IsFull(MyClient client) =>
        UnderWay(client.m_stateSyncPacketId, client.m_lastReceivedAckId) >= Limit;

    [HarmonyPatch(nameof(MyClient.IsAckAvailable))]
    [HarmonyPrefix]
    private static bool Full(MyClient __instance, ref bool __result)
    {
        if (!IsFull(__instance))
            return true;
        __result = false;
        return false;
    }

    /// <summary>In a pause the game sends an empty packet every 0.4 s. Once the client answers one, it has had all before or
    /// they are lost. They have numbers too, and a client that stands still for 23 s would use up the rest: then the
    /// last ones are sent again.</summary>
    [HarmonyPatch("SendEmptyStateSync")]
    [HarmonyPrefix]
    [HarmonyPriority(Priority.Last)]
    private static void Empty(MyClient __instance, bool __runOriginal, out byte? __state)
    {
        byte last = __instance.m_stateSyncPacketId;
        __state = null;
        if (!__runOriginal || UnderWay(last, __instance.m_lastReceivedAckId) < Most)
            return;
        __state = last;
        __instance.m_stateSyncPacketId = Windows.GetOrCreateValue(__instance).Again(last);
    }

    [HarmonyPatch("SendEmptyStateSync")]
    [HarmonyPostfix]
    private static void Emptied(MyClient __instance, byte? __state)
    {
        if (__state is { } last)
            __instance.m_stateSyncPacketId = last;
    }

    [HarmonyPatch(nameof(MyClient.WritePacketHeader))]
    [HarmonyPrefix]
    private static bool Number(MyClient __instance, bool streaming, ref bool __result)
    {
        if (
            streaming
            || Windows
                .GetOrCreateValue(__instance)
                .Next(
                    ref __instance.m_stateSyncPacketId,
                    __instance.m_lastReceivedAckId,
                    Environment.TickCount64
                )
        )
            return true;
        __result = false; // The states stay in the queue.
        return false;
    }

    [HarmonyPatch(nameof(MyClient.WritePacketHeader))]
    [HarmonyPostfix]
    private static void Numbered(MyClient __instance, bool streaming, bool __result)
    {
        if (!streaming && __result)
            Windows
                .GetOrCreateValue(__instance)
                .Sent(__instance.m_stateSyncPacketId, Environment.TickCount64);
    }

    [HarmonyPatch("OnAck")]
    [HarmonyPrefix]
    private static void Answer(MyClient __instance, byte ackId) =>
        Windows.GetOrCreateValue(__instance).Answered(ackId);

    [HarmonyPatch(nameof(MyClient.OnClientAcks))]
    [HarmonyPostfix]
    private static void Answers(MyClient __instance)
    {
        byte newest = __instance.m_lastReceivedAckId;
        if (
            !Windows
                .GetOrCreateValue(__instance)
                .GivesUp(newest, IsFull(__instance), Environment.TickCount64)
        )
            return;
        MyLog.Default.WriteLineAndConsole(
            $"[ClusterPlugin] states: client {__instance.State.EndpointId.Id} answers nothing that was sent after packet {newest}, sent again"
        );
        // The next answer declares them lost.
        __instance.m_lastReceivedAckId = __instance.m_stateSyncPacketId;
    }
}
