using System;
using VRage.Library.Utils;

namespace ClusterPlugin;

/// <summary>
/// Seam holder for <see cref="Sandbox.Engine.Multiplayer.MyMultiplayerServerBase"/>. Harmony side:
/// Shared/Patches/MyMultiplayerServerBasePatch.cs (ReplicationClockPatch postfix on GetUpdateTime, and the prefix on
/// OnWorldRequest).
/// </summary>
public static class MyMultiplayerServerBaseSeams
{
    public static Func<MyTimeSpan, MyTimeSpan> ClusterAdjustUpdateTime;

    /// <summary>A client asked for its world: the argument is its Steam id.</summary>
    public static Action<ulong> ClusterBeforeWorldRequest;
}
